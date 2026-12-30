using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;

namespace SiloPlayer.Views.Dialogs;

/// <summary>
/// The dialog behind "Catch me up" (official #6930, #6941; <c>CatchMeUpDialog.tsx</c>): the season's earlier
/// episodes in order (or, on a season's first episode, last season as a closed group), then the title Play
/// resumes up to where the viewer stopped, and a button that plays it. It seeks nothing. Rows are updated in
/// place as recaps arrive, so what is open stays open and the scroll position stays.
/// </summary>
public sealed class CatchMeUpDialog : ContentDialog
{
    private const double FullWidth = 576, FullHeight = 640, NarrowWidth = 640;

    private readonly TitleRecapSession _session;
    private readonly bool _splitFilm;
    private readonly Grid _root = new();
    private readonly TextBlock _subtitle;
    private readonly Border _strip;
    private readonly ScrollViewer _scroll;
    private readonly StackPanel _content = new() { Padding = new Thickness(0, 12, 0, 12) };
    private readonly Border _fadeTop, _fadeBottom;
    private readonly Grid _footer = new() { ColumnSpacing = 12, RowSpacing = 8 };
    private readonly TextBlock _summary;
    private readonly Button _play;
    private readonly TextBlock _playText;
    private readonly HashSet<string> _openStops = [], _openBullets = [];
    private readonly Dictionary<string, int> _chosen = [];
    private readonly Dictionary<string, Action<int>> _sentenceToggles = [];
    private readonly Dictionary<string, Control> _focusable = [];

    public event Action<TitleRecapTarget>? PlayRequested;

    public CatchMeUpDialog(TitleRecapSession session, bool splitFilm)
    {
        _session = session;
        _splitFilm = splitFilm;
        var title = AppStrings.Get("web.detail.catchMeUp.title", fallback: "Catch me up");
        AutomationProperties.SetName(this, title);

        var header = new Grid { Padding = new Thickness(20, 20, 16, 12), ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var words = new StackPanel { Spacing = 4 };
        var heading = Words(title, 18);
        heading.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(heading, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        words.Children.Add(heading);
        _subtitle = Words("", 14, muted: true);
        _subtitle.Name = "CatchUpSubtitle";
        words.Children.Add(_subtitle);
        header.Children.Add(words);
        var close = EditorDialogPresentation.CornerClose(this);
        close.VerticalAlignment = VerticalAlignment.Top;
        AutomationProperties.SetAutomationId(close, "catch-up-close");
        Grid.SetColumn(close, 1);
        header.Children.Add(close);

        _strip = new Border
        {
            Name = "CatchUpTranslation",
            Background = Brush("SecondaryBackgroundBrush"),
            BorderBrush = Brush("BorderBrush"),
            BorderThickness = new Thickness(0, 1, 0, 1),
            Padding = new Thickness(20, 6, 20, 2),
            Visibility = Visibility.Collapsed,
        };

        _scroll = new ScrollViewer
        {
            Name = "CatchUpScroll",
            Content = _content,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Disabled,
        };
        ScrollbarGutter.Reserve(_scroll);
        var background = (Windows.UI.Color)Application.Current.Resources["AppBackgroundColor"];
        _fadeTop = Fade(background, top: true);
        _fadeBottom = Fade(background, top: false);
        var area = new Grid();
        area.Children.Add(_scroll);
        area.Children.Add(_fadeTop);
        area.Children.Add(_fadeBottom);
        _scroll.ViewChanged += (_, _) => UpdateFades();
        _scroll.SizeChanged += (_, _) => UpdateFades();
        _content.SizeChanged += (_, _) => UpdateFades();

        _summary = Words(AppStrings.Get("web.player.companion.footer.plain", fallback: "AI summary of subtitles."), 12, muted: true);
        _summary.VerticalAlignment = VerticalAlignment.Center;
        _playText = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        label.Children.Add(Icon("M6 3 20 12 6 21z", 16, Brush("AccentForegroundBrush"), filled: true));
        label.Children.Add(_playText);
        _play = new Button
        {
            Content = label,
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            CornerRadius = new CornerRadius(18),
            MinHeight = 36,
        };
        AutomationProperties.SetAutomationId(_play, "catch-up-play");
        _play.Click += (_, _) =>
        {
            if (_play.Tag is TitleRecapTarget target) PlayRequested?.Invoke(target);
            Hide();
        };
        _footer.Children.Add(_summary);
        _footer.Children.Add(_play);
        var footer = new Border { BorderBrush = Brush("BorderBrush"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(20, 12, 20, 12), Child = _footer };

        foreach (var height in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto })
            _root.RowDefinitions.Add(new() { Height = height });
        foreach (var (row, element) in new FrameworkElement[] { header, _strip, area, footer }.Index())
        {
            Grid.SetRow(element, row);
            _root.Children.Add(element);
        }
        Content = _root;

        // Focus starts on Play, not on whichever recap row happens to come first. The dialog picks a first control
        // of its own, Close, before or after Play can take the focus: that choice is passed on to Play, until the
        // viewer presses something.
        var opened = false;
        var interacted = false;
        var closeQueued = false;
        void PlayLoaded(object sender, RoutedEventArgs args)
        {
            _play.Loaded -= PlayLoaded;
            FocusPlay();
        }
        void FocusPlay()
        {
            if (!opened || interacted || XamlRoot is not { } root) return;
            var focused = FocusManager.GetFocusedElement(root);
            if (focused != null && !ReferenceEquals(focused, close) && !ReferenceEquals(focused, this)) return;
            if (!_play.IsLoaded)
            {
                _play.Loaded -= PlayLoaded;
                _play.Loaded += PlayLoaded;
                return;
            }
            _play.Focus(FocusState.Programmatic);
        }
        _root.PreviewKeyDown += (_, _) => interacted = true;
        _root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => interacted = true), true);
        close.GotFocus += (_, _) =>
        {
            if (closeQueued || interacted) return;
            closeQueued = true;
            DispatcherQueue.TryEnqueue(FocusPlay);
        };

        Opened += (_, _) =>
        {
            opened = true;
            if (XamlRoot != null) XamlRoot.Changed += RootChanged;
            // Queued, so it follows the dialog's own choice of a first control where that has been made.
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, FocusPlay);
        };
        Closing += (_, _) => opened = false;
        Closed += (_, _) =>
        {
            opened = false;
            _play.Loaded -= PlayLoaded;
            _session.Changed -= Render;
            if (XamlRoot != null) XamlRoot.Changed -= RootChanged;
        };
    }

    /// <summary>
    /// Opens at its final size, from what the page has already read, then asks for what is missing. A dialog
    /// that cannot open (another one is up) throws before anything is asked for.
    /// </summary>
    public Windows.Foundation.IAsyncOperation<ContentDialogResult> OpenAsync(XamlRoot root)
    {
        XamlRoot = root;
        // A movie whose recap is all there is takes its own height. Anything still being read or written,
        // and a series' episodes, fill a dialog of fixed height, so arriving text moves nothing.
        _sizedToContent = _session.IsMovie && !Waiting();
        var (width, height) = Bounds();
        EditorDialogPresentation.Configure(this, width, new Thickness(0));
        Resources["ContentDialogMaxHeight"] = height;
        Resources["ContentDialogMinHeight"] = 0d;
        Reflow();
        Render();
        var showing = ShowAsync();
        _session.Changed += Render;
        _ = _session.OpenAsync();
        return showing;
    }

    private bool _sizedToContent;

    private bool Waiting()
    {
        string[] kinds = [TitleRecapSession.SoFarKind, TitleRecapSession.PreviouslyKind, TitleRecapSession.LastSeasonKind];
        return kinds.Any(kind => TitleRecapSession.Section(_session.Read, kind) is { } section
            && (TitleRecapRules.IsPreparing(section) || section.State == "not_started" || section.Translation?.State == "not_started"));
    }

    private (double Width, double Height) Bounds()
    {
        var view = XamlRoot?.Size ?? new Windows.Foundation.Size(1280, 800);
        return (Math.Min(FullWidth, Math.Max(280, view.Width - 32)), Math.Min(FullHeight, Math.Floor(view.Height * .85)));
    }

    private void RootChanged(XamlRoot root, XamlRootChangedEventArgs args) => Reflow();

    private void Reflow()
    {
        var (width, height) = Bounds();
        Resources["ContentDialogMaxWidth"] = width;
        _root.Width = width - 2; // the dialog's 1 px border
        _root.Height = _sizedToContent ? double.NaN : height - 2;
        _root.MaxHeight = height - 2;
        LayOutFooter((XamlRoot?.Size.Width ?? 1280) < NarrowWidth);
    }

    // DialogFooter: a row with the note at the start, or on a narrow window the button above the note.
    private void LayOutFooter(bool narrow)
    {
        _footer.ColumnDefinitions.Clear();
        _footer.RowDefinitions.Clear();
        if (narrow)
        {
            _footer.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            _footer.RowDefinitions.Add(new() { Height = GridLength.Auto });
            _footer.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetRow(_play, 0); Grid.SetColumn(_play, 0); Grid.SetRow(_summary, 1); Grid.SetColumn(_summary, 0);
            _play.HorizontalAlignment = _summary.HorizontalAlignment = HorizontalAlignment.Center;
            return;
        }
        _footer.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        _footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetRow(_summary, 0); Grid.SetColumn(_summary, 0); Grid.SetRow(_play, 0); Grid.SetColumn(_play, 1);
        _summary.HorizontalAlignment = HorizontalAlignment.Left;
        _play.HorizontalAlignment = HorizontalAlignment.Right;
    }

    private void UpdateFades()
    {
        _fadeTop.Opacity = _scroll.VerticalOffset > 1 ? 1 : 0;
        _fadeBottom.Opacity = _scroll.ScrollableHeight - _scroll.VerticalOffset > 1 ? 1 : 0;
    }

    private static Border Fade(Windows.UI.Color color, bool top)
    {
        var clear = Windows.UI.Color.FromArgb(0, color.R, color.G, color.B);
        var brush = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(0, 1) };
        brush.GradientStops.Add(new() { Color = top ? color : clear, Offset = 0 });
        brush.GradientStops.Add(new() { Color = top ? clear : color, Offset = 1 });
        return new Border
        {
            Height = 24,
            Background = brush,
            IsHitTestVisible = false,
            Opacity = 0,
            Margin = new Thickness(0, 0, 14, 0),
            VerticalAlignment = top ? VerticalAlignment.Top : VerticalAlignment.Bottom,
        };
    }

    // ----- Drawing --------------------------------------------------------------------------------------------------

    private sealed record Row(string Key, string Signature, Func<FrameworkElement> Build, Action<FrameworkElement>? Update = null);
    private sealed record RowMark(string Key, string Signature);

    // Keeps every row that did not change, so nothing already on screen is rebuilt or moved for one new one.
    private static void Reconcile(Panel panel, IReadOnlyList<Row> rows)
    {
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var found = -1;
            for (var at = index; at < panel.Children.Count && found < 0; at++)
                if (((FrameworkElement)panel.Children[at]).Tag is RowMark mark && mark.Key == row.Key) found = at;
            FrameworkElement element;
            if (found >= 0 && ((RowMark)((FrameworkElement)panel.Children[found]).Tag).Signature == row.Signature)
            {
                element = (FrameworkElement)panel.Children[found];
                if (found != index) { panel.Children.RemoveAt(found); panel.Children.Insert(index, element); }
            }
            else
            {
                if (found >= 0) panel.Children.RemoveAt(found);
                element = row.Build();
                element.Tag = new RowMark(row.Key, row.Signature);
                panel.Children.Insert(index, element);
            }
            row.Update?.Invoke(element);
        }
        while (panel.Children.Count > rows.Count) panel.Children.RemoveAt(panel.Children.Count - 1);
    }

    private static string Signature(params object?[] parts) => string.Join('\u001f', parts);
    private static string SentencesSignature(IEnumerable<TitleRecapSentence> sentences)
        => string.Join('\u001e', sentences.Select(sentence => Signature(sentence.Text, sentence.Line?.Text, sentence.Line?.StartSeconds)));

    private void Render()
    {
        var read = _session.Read;
        if (read == null)
        {
            _play.Tag = null;
            _play.IsEnabled = false;
            _root.Visibility = Visibility.Collapsed;
            Hide();
            return;
        }
        var target = read.Target;
        var episode = _session.Episode;
        var focused = XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as Control : null;
        var focusedId = focused == null ? "" : AutomationProperties.GetAutomationId(focused);

        var subtitle = TitleRecapRules.Subtitle(target, _session.IsMovie, episode);
        _subtitle.Text = subtitle ?? "";
        // An episode's subtitle keeps its line while the episode's name is still being read.
        _subtitle.Visibility = subtitle != null || !_session.IsMovie ? Visibility.Visible : Visibility.Collapsed;

        // One recap can be translated while the other still is not, or could not be: each says so.
        var translations = TitleRecapRules.TranslationRows(read.Previously, read.SoFar, _session.TranslationState);
        var arrived = _session.Original != null;
        var stripSignature = string.Join('\u001d', translations.Select(section =>
            TranslationSignature(section, _session.ShowOriginal, arrived, _session.OriginalFailed)));
        if (_strip.Tag as string != stripSignature)
        {
            _strip.Tag = stripSignature;
            var lines = new StackPanel();
            foreach (var section in translations)
                if (TranslationRow(section, _session.ShowOriginal, arrived, _session.OriginalFailed,
                        asked => _ = _session.SetOriginalAsync(asked), "catch-up-original") is { } line)
                    lines.Children.Add(line);
            _strip.Child = lines.Children.Count > 0 ? lines : null;
        }
        _strip.Visibility = _strip.Child == null ? Visibility.Collapsed : Visibility.Visible;

        // The recap as the viewer asked to see it: translated, or as written.
        var shown = _session.ShowOriginal ? _session.Original ?? read : read;
        List<Row> rows = [];
        var lost = TitleRecapRules.LostSubtitles(read, shown);
        if (lost) rows.Add(new("lost-subtitles", "", LostSubtitlesLine));
        var premiere = read.Previously?.State == "empty" && TitleRecapRules.HasRecap(read.LastSeason);
        if (premiere && episode?.Season is { } season)
            rows.Add(new("premiere", season.ToString(CultureInfo.InvariantCulture), () => Premiere(season)));
        if (TitleRecapRules.HasRecap(read.LastSeason))
        {
            var range = read.LastSeason!.Range;
            rows.Add(new("last-season", Signature(range?.Season, range?.FirstEpisode, range?.LastEpisode), () => LastSeasonGroup(range), UpdateLastSeason));
        }

        // A file that lost its subtitles has nothing of this title to show, so no row stands for it.
        var current = TitleRecapRules.HasRecap(read.SoFar) && shown.SoFar is { } soFar && soFar.State != "empty" ? soFar : null;
        void UpdateCurrentIn(FrameworkElement element) => UpdateCurrent(Descendant(element), current!, read.SoFar, target, episode);
        if (_session.IsMovie)
        {
            if (current != null) rows.Add(new("current", "", () => Inset(new CurrentRecap()), UpdateCurrentIn));
        }
        else
        {
            var previously = shown.Previously;
            var named = !lost && TitleRecapRules.HasRecap(read.Previously) && previously != null;
            var refused = _session.IsRefused(TitleRecapSession.PreviouslyKind);
            var busy = named && TitleRecapRules.IsWriting(previously, refused);
            var notice = named && !busy ? TitleRecapRules.Notice(previously!, TitleRecapSession.PreviouslyKind, refused) : null;
            var stops = TitleRecapRules.Timeline(previously?.State == "ready" ? previously.Bullets : [], _session.Earlier);
            var entries = stops.Select((stop, index) => StopRow(stop, last: index == stops.Count - 1 && current == null)).ToList();
            if (current != null) entries.Add(new("current", "", () => Stop(new CurrentRecap(), current: true, last: true), UpdateCurrentIn));
            rows.Add(new("previously", "", PreviouslyRecap, element =>
            {
                var recap = (RecapArrival)element;
                var timeline = (Panel)recap.Children[1];
                recap.Show(busy, TitleRecapRules.WritingLabel(TitleRecapSession.PreviouslyKind), notice, null, () => Reconcile(timeline, entries));
            }));
        }
        Reconcile(_content, rows);

        // Its room is kept while there is no recap, so the note's arrival moves nothing.
        var summary = TitleRecapRules.SummaryShown(_session.LastSeasonRead, shown, _session.LastSeasonOpen);
        _summary.Opacity = summary ? 1 : 0;
        AutomationProperties.SetAccessibilityView(_summary, summary
            ? Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Content : Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        _play.Tag = target;
        _play.Visibility = target == null ? Visibility.Collapsed : Visibility.Visible;
        _playText.Text = TitleRecapRules.PlayLabel(target, episode);
        AutomationProperties.SetName(_play, _playText.Text);

        // A rebuilt row gives its keyboard focus to its replacement.
        if (focusedId.Length > 0 && _focusable.TryGetValue(focusedId, out var replacement) && !ReferenceEquals(replacement, focused))
            DispatcherQueue.TryEnqueue(() => replacement.Focus(FocusState.Programmatic));
    }

    private static FrameworkElement Inset(FrameworkElement element) => new Border { Padding = new Thickness(20, 0, 20, 0), Child = element };

    private FrameworkElement Premiere(int season)
    {
        var panel = new StackPanel();
        var heading = Words(AppStrings.Uppercase(AppStrings.Get("web.player.companion.tabs.previously", fallback: "Previously on")), 11, muted: true);
        heading.FontWeight = FontWeights.Bold;
        heading.CharacterSpacing = 100;
        heading.Margin = new Thickness(16, 0, 16, 4);
        panel.Children.Add(heading);
        panel.Children.Add(Notice(AppStrings.Get("web.detail.catchMeUp.firstEpisodeOfSeason",
            new Dictionary<string, object?> { ["season"] = season }, $"This is the first episode of Season {season}.")));
        return panel;
    }

    private static TextBlock Notice(string text)
    {
        var notice = Words(text, 14);
        notice.Padding = new Thickness(16, 8, 16, 12);
        AutomationProperties.SetLiveSetting(notice, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        return notice;
    }

    private static FrameworkElement LostSubtitlesLine()
    {
        var line = Notice(TitleRecapRules.NoSubtitlesText);
        line.Name = "CatchUpNoSubtitles";
        line.Padding = new Thickness(20, 12, 20, 12);
        return line;
    }

    // ----- The wait and the arrival ---------------------------------------------------------------------------------

    private static SolidColorBrush Ink => (SolidColorBrush)Brush("PrimaryTextBrush");

    private static RecapArrival Arrival(FrameworkElement content, Func<IEnumerable<FrameworkElement>> rows, int placeholderRows = 3,
        bool timed = true, Func<FrameworkElement?>? standing = null)
    {
        var recap = new RecapArrival(Ink, content, rows, placeholderRows, timed, standing);
        recap.Status.Font = (FontFamily)Application.Current.Resources["ThemeFontFamily"];
        return recap;
    }

    private static string? KeyOf(UIElement element) => ((element as FrameworkElement)?.Tag as RowMark)?.Key;

    // "Previously on" is the timeline; the episode Play resumes stands under it from the start and glides.
    private static FrameworkElement PreviouslyRecap()
    {
        var timeline = new StackPanel { Name = "CatchUpTimeline", Padding = new Thickness(20, 0, 20, 0) };
        var recap = Arrival(timeline, () => timeline.Children.OfType<FrameworkElement>().Where(stop => KeyOf(stop) != "current"), timed: false,
            standing: () => timeline.Children.OfType<FrameworkElement>().FirstOrDefault(stop => KeyOf(stop) == "current"));
        recap.Name = "CatchUpPreviously";
        return recap;
    }

    // ----- What Play resumes ----------------------------------------------------------------------------------------

    private sealed class CurrentRecap : StackPanel
    {
        internal TextBlock Heading { get; }
        internal StackPanel Body { get; } = new();
        internal RecapArrival Recap { get; }

        internal CurrentRecap()
        {
            Name = "CatchUpCurrent";
            Spacing = 2;
            Heading = Words("", 13);
            Heading.FontWeight = FontWeights.SemiBold;
            Recap = Arrival(Body, () => Body.Children.OfType<FrameworkElement>().Where(row => KeyOf(row) == "read"), placeholderRows: 1, timed: false);
            // The status line and the placeholders carry their own padding, so their words stand under the heading's.
            Recap.Margin = new Thickness(-16, 0, -16, 0);
            Children.Add(Heading);
            Children.Add(Recap);
        }
    }

    // The row is the part itself in a movie's inset, or one of the children of its stop.
    private static CurrentRecap Descendant(FrameworkElement row)
        => row is Border { Child: CurrentRecap inset } ? inset : ((Grid)row).Children.OfType<CurrentRecap>().Single();

    private void UpdateCurrent(CurrentRecap current, TitleRecapSection soFar, TitleRecapSection? read, TitleRecapTarget? target,
        TitleRecapPlayEpisode? episode)
    {
        current.Heading.Text = TitleRecapRules.SoFarHeading(soFar, target, _session.IsMovie, _splitFilm, episode);
        var events = soFar.Events ?? [];
        var refused = _session.IsRefused(TitleRecapSession.SoFarKind);
        var busy = events.Count == 0 && TitleRecapRules.IsWriting(soFar, refused);
        var notice = events.Count == 0 && !busy ? TitleRecapRules.Notice(soFar, TitleRecapSession.SoFarKind, refused) : null;
        var standIn = events.Count > 0 ? TitleRecapRules.StandIn(read, refused, target?.ResumeSeconds ?? 0) : null;
        List<Row> rows = [];
        if (events.Count > 0)
            rows.Add(new("read", SentencesSignature(events), () => new Border { Padding = new Thickness(16, 0, 16, 0), Child = RecapRead("current", events) }));
        if (standIn is { } line)
            rows.Add(new("stand-in", "", () =>
            {
                var status = new RecapStatusLine(Ink, new Thickness(16, 12, 16, 12)) { Name = "CatchUpStandIn" };
                status.Font = (FontFamily)Application.Current.Resources["ThemeFontFamily"];
                return status;
            }, element => ((RecapStatusLine)element).Set(line.Text, line.Writing)));
        current.Recap.Show(busy, TitleRecapRules.WritingLabel(TitleRecapSession.SoFarKind), notice,
            events.Count > 0 ? soFar.UpToSeconds : null, () => Reconcile(current.Body, rows));
    }

    // A recap as a short read. Choosing a sentence shows, under the text, the subtitle line it rests on.
    private FrameworkElement RecapRead(string key, IReadOnlyList<TitleRecapSentence> sentences)
    {
        var panel = new StackPanel();
        var text = new RichTextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 15, LineHeight = 23, IsTextSelectionEnabled = false, TextReadingOrder = TextReadingOrder.DetectFromContent, Foreground = Brush("PrimaryTextBrush") };
        text.FontFamily = (FontFamily)Application.Current.Resources["ThemeFontFamily"];
        foreach (var name in new[] { "HyperlinkForeground", "HyperlinkForegroundPointerOver", "HyperlinkForegroundPressed" })
            text.Resources[name] = Brush("PrimaryTextBrush");
        var cited = new StackPanel();
        var quote = new Border
        {
            Name = "CatchUpCitedLine",
            Child = cited,
            Margin = new Thickness(0, 8, 0, 0),
            Padding = new Thickness(12, 0, 0, 0),
            BorderThickness = new Thickness(2, 0, 0, 0),
            BorderBrush = Brush("BorderBrush"),
        };
        var paragraph = new Paragraph();
        var ranges = new (int Start, int Length)[sentences.Count];
        var offset = 0;
        for (var index = 0; index < sentences.Count; index++)
        {
            var sentence = sentences[index];
            ranges[index] = (offset, sentence.Text.Length);
            offset += sentence.Text.Length + 1;
            if (sentence.Line != null)
            {
                var chosen = index;
                var link = new Hyperlink { UnderlineStyle = UnderlineStyle.None, Foreground = Brush("PrimaryTextBrush") };
                link.Inlines.Add(new Run { Text = sentence.Text });
                link.Click += (_, _) => Toggle(chosen);
                paragraph.Inlines.Add(link);
            }
            else paragraph.Inlines.Add(new Run { Text = sentence.Text });
            paragraph.Inlines.Add(new Run { Text = " " });
        }
        text.Blocks.Add(paragraph);
        panel.Children.Add(text);
        panel.Children.Add(quote);

        void Show()
        {
            var line = _chosen.TryGetValue(key, out var chosen) && chosen < sentences.Count ? sentences[chosen].Line : null;
            text.TextHighlighters.Clear();
            cited.Children.Clear();
            quote.Visibility = line == null ? Visibility.Collapsed : Visibility.Visible;
            if (line == null) return;
            var highlight = new TextHighlighter { Background = Brush("AccentBackgroundBrush"), Foreground = Brush("PrimaryTextBrush") };
            highlight.Ranges.Add(new TextRange { StartIndex = ranges[chosen].Start, Length = ranges[chosen].Length });
            text.TextHighlighters.Add(highlight);
            cited.Children.Add(Words(line.Text, 13));
            cited.Children.Add(Words(TitleRecapRules.Clock(line.StartSeconds), 13, muted: true));
        }

        void Toggle(int index)
        {
            if (_chosen.TryGetValue(key, out var held) && held == index) _chosen.Remove(key);
            else _chosen[key] = index;
            Show();
        }

        _sentenceToggles[key] = Toggle;
        Show();
        return panel;
    }

    // ----- The timeline ---------------------------------------------------------------------------------------------

    // A 12 px ring on a 2 px line that runs down to the next one; the episode Play resumes is filled.
    private static FrameworkElement Stop(FrameworkElement body, bool current, bool last)
    {
        var stop = new Grid();
        stop.ColumnDefinitions.Add(new() { Width = new GridLength(28) });
        stop.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        if (!last)
            stop.Children.Add(new Border
            {
                Width = 2,
                Background = Brush("BorderBrush"),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(5, 20, 0, -8),
            });
        stop.Children.Add(new Border
        {
            Width = 12,
            Height = 12,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(2),
            BorderBrush = current ? Brush("PrimaryTextBrush") : Brush("SecondaryTextBrush"),
            Background = current ? Brush("PrimaryTextBrush") : Brush("AppBackgroundBrush"),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 4, 0, 0),
        });
        body.Margin = new Thickness(0, 0, 0, current ? 4 : 16);
        Grid.SetColumn(body, 1);
        stop.Children.Add(body);
        return stop;
    }

    private Row StopRow(TitleRecapStop stop, bool last)
    {
        var id = stop.Episode.Id;
        var heading = TitleRecapRules.StopHeading(stop.Episode);
        var summary = string.Join(' ', stop.Summary);
        var sentences = stop.Sentences;
        var translation = _session.EpisodeTranslationState(stop.Detail);
        return new("stop:" + id, Signature(heading, summary, translation, stop.Detail?.Translation?.State, last, SentencesSignature(sentences)), () =>
        {
            var words = new StackPanel { Spacing = 2 };
            var title = Words(heading, 13, muted: true);
            title.FontWeight = FontWeights.SemiBold;
            words.Children.Add(title);
            var brief = Words(summary, 15);
            brief.Name = "CatchUpSummary";
            words.Children.Add(brief);
            if (sentences.Count == 0)
            {
                brief.Visibility = summary.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                return Stop(words, current: false, last);
            }

            var chevron = Icon("m6 9 6 6 6-6", 16, Brush("SecondaryTextBrush"));
            chevron.VerticalAlignment = VerticalAlignment.Top;
            chevron.RenderTransformOrigin = new Windows.Foundation.Point(.5, .5);
            var head = new Grid { ColumnSpacing = 12 };
            head.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            head.Children.Add(words);
            Grid.SetColumn(chevron, 1);
            head.Children.Add(chevron);
            var button = RowButton(head, new Thickness(8, 4, 8, 4), "catch-up-stop-" + id);
            button.Margin = new Thickness(-8, -4, -8, -4);
            AutomationProperties.SetName(button, summary.Length == 0 ? heading : heading + ". " + summary);
            var detail = new StackPanel { Name = "CatchUpDetail", Spacing = 4, Margin = new Thickness(0, 6, 0, 0) };
            var body = new StackPanel();
            body.Children.Add(button);
            body.Children.Add(detail);

            void Show()
            {
                var open = _openStops.Contains(id);
                brief.Visibility = !open && summary.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                chevron.RenderTransform = new RotateTransform { Angle = open ? 180 : 0 };
                detail.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                if (!open || detail.Children.Count > 0) return;
                detail.Children.Add(RecapRead("stop:" + id, sentences));
                if (translation is not ("failed" or "preparing")) return;
                detail.Children.Add(Words(translation == "failed"
                    ? AppStrings.Get("web.player.companion.translation.failed", fallback: "Couldn’t translate recap. Showing original.")
                    : AppStrings.Get("web.player.companion.translation.translating", fallback: "Translating recap…"), 12, muted: true));
            }

            button.Click += (_, _) =>
            {
                if (!_openStops.Remove(id))
                {
                    _openStops.Add(id);
                    if (stop.Detail != null) _ = _session.OpenEpisodeAsync(stop.Detail);
                }
                Show();
            };
            Show();
            return Stop(body, current: false, last);
        });
    }

    // ----- Last season ----------------------------------------------------------------------------------------------

    private FrameworkElement LastSeasonGroup(TitleRecapRange? range)
    {
        var head = new Grid { ColumnSpacing = 12 };
        head.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var title = Words(TitleRecapRules.LastSeasonTitle(range), 14);
        title.FontWeight = FontWeights.SemiBold;
        head.Children.Add(title);
        var meta = Words("", 12, muted: true);
        meta.Name = "CatchUpLastSeasonMeta";
        meta.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(meta, 1);
        head.Children.Add(meta);
        var button = RowButton(head, new Thickness(10, 8, 10, 8), "catch-up-last-season");
        button.Margin = new Thickness(6, 4, 6, 4);
        button.MinHeight = 40;
        button.Click += (_, _) => _ = _session.SetLastSeasonOpenAsync(!_session.LastSeasonOpen);
        var rows = new StackPanel();
        var panel = new StackPanel();
        panel.Children.Add(button);
        panel.Children.Add(Arrival(rows, () => rows.Children.OfType<FrameworkElement>().Where(row => KeyOf(row)?.StartsWith("bullet:", StringComparison.Ordinal) == true)));
        return new Border
        {
            Name = "CatchUpLastSeason",
            Child = panel,
            Margin = new Thickness(8, 0, 8, 12),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            BorderBrush = Brush("BorderBrush"),
        };
    }

    private void UpdateLastSeason(FrameworkElement group)
    {
        var panel = (StackPanel)((Border)group).Child;
        var button = (Button)panel.Children[0];
        var recap = (RecapArrival)panel.Children[1];
        var body = (StackPanel)recap.Children[1];
        var open = _session.LastSeasonOpen;
        var range = _session.Read?.LastSeason?.Range;
        var meta = ((Grid)button.Content).Children.OfType<TextBlock>().Last();
        meta.Text = TitleRecapRules.LastSeasonMeta(range, open) ?? "";
        AutomationProperties.SetName(button, TitleRecapRules.LastSeasonTitle(range) + (meta.Text.Length == 0 ? "" : ", " + meta.Text));
        _focusable["catch-up-last-season"] = button;
        recap.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        // A group that is opened again shows as it would the first time.
        if (!open) { recap.Reset(); return; }

        var translated = _session.LastSeasonLoaded ? _session.Read?.LastSeason : null;
        var answer = _session.LastSeasonRead?.LastSeason;
        var arrived = _session.Original?.LastSeason?.Bullets != null;
        List<Row> rows = [];
        var refused = _session.IsRefused(TitleRecapSession.LastSeasonKind);
        var failed = _session.LastSeasonFailed && answer == null;
        var busy = !failed && (answer == null || TitleRecapRules.IsWriting(answer, refused));
        var notice = failed ? TitleRecapRules.FailedText
            : busy || answer == null ? null : TitleRecapRules.Notice(answer, TitleRecapSession.LastSeasonKind, refused);
        if (answer?.State == "ready")
        {
            var bullets = answer.Bullets ?? [];
            for (var index = 0; index < bullets.Count; index++) rows.Add(BulletRow(bullets[index], index));
            var signature = TranslationSignature(translated, _session.ShowLastSeasonOriginal, arrived, _session.OriginalFailed);
            if (translated?.Translation != null)
                rows.Add(new("translation", signature, () => new Border
                {
                    Padding = new Thickness(16, 4, 16, 4),
                    Child = TranslationRow(translated, _session.ShowLastSeasonOriginal, arrived, _session.OriginalFailed,
                        asked => _ = _session.SetLastSeasonOriginalAsync(asked), "catch-up-last-season-original"),
                }));
        }
        recap.Show(busy, TitleRecapRules.WritingLabel(TitleRecapSession.LastSeasonKind), notice, null, () => Reconcile(body, rows));
    }

    private Row BulletRow(TitleRecapBullet bullet, int index)
    {
        var line = bullet.Line;
        var key = Signature(bullet.Episode?.Id, line?.StartSeconds, index);
        var label = TitleRecapRules.BulletLabel(bullet.Episode, line);
        return new("bullet:" + key, Signature(bullet.Text, label, line?.Text), () =>
        {
            var grid = new Grid { ColumnSpacing = 12 };
            foreach (var width in new[] { new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto })
                grid.ColumnDefinitions.Add(new() { Width = width });
            grid.Children.Add(Words(bullet.Text, 14));
            var when = Words(label, 12, muted: true);
            when.VerticalAlignment = VerticalAlignment.Center;
            if (line == null)
            {
                var chip = new Border
                {
                    BorderThickness = new Thickness(1),
                    BorderBrush = Brush("BorderBrush"),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(6, 1, 6, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = Words(AppStrings.Get("web.player.companion.bullet.episodeDescription", fallback: "Episode description"), 11),
                };
                Grid.SetColumn(chip, 1);
                Grid.SetColumn(when, 2);
                grid.Children.Add(chip);
                grid.Children.Add(when);
                return new Border { Child = grid, Margin = new Thickness(6, 0, 6, 0), Padding = new Thickness(10, 8, 10, 8), MinHeight = 40 };
            }

            var chevron = Icon("m6 9 6 6 6-6", 16, Brush("SecondaryTextBrush"));
            chevron.RenderTransformOrigin = new Windows.Foundation.Point(.5, .5);
            Grid.SetColumn(when, 1);
            Grid.SetColumn(chevron, 2);
            grid.Children.Add(when);
            grid.Children.Add(chevron);
            var button = RowButton(grid, new Thickness(10, 8, 10, 8), "catch-up-bullet-" + index.ToString(CultureInfo.InvariantCulture));
            button.Margin = new Thickness(6, 0, 6, 0);
            button.MinHeight = 40;
            AutomationProperties.SetName(button, bullet.Text + " " + label);
            var cited = new StackPanel { Spacing = 4 };
            cited.Children.Add(Words(line.Text, 13));
            cited.Children.Add(Words(TitleRecapRules.CitedLine(bullet.Episode, line), 12, muted: true));
            var quote = new Border
            {
                Name = "CatchUpBulletLine",
                Child = cited,
                Margin = new Thickness(12, 0, 12, 8),
                Padding = new Thickness(10, 8, 10, 8),
                BorderThickness = new Thickness(2, 0, 0, 0),
                BorderBrush = Brush("BorderBrush"),
                Background = Brush("SecondaryBackgroundBrush"),
                CornerRadius = new CornerRadius(0, 8, 8, 0),
            };

            void Show()
            {
                var open = _openBullets.Contains(key);
                quote.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                chevron.RenderTransform = new RotateTransform { Angle = open ? 180 : 0 };
            }

            button.Click += (_, _) =>
            {
                if (!_openBullets.Remove(key)) _openBullets.Add(key);
                Show();
            };
            Show();
            var panel = new StackPanel();
            panel.Children.Add(button);
            panel.Children.Add(quote);
            return panel;
        });
    }

    // ----- Translation ----------------------------------------------------------------------------------------------

    private string TranslationSignature(TitleRecapSection? section, bool asked, bool arrived, bool failed)
        => Signature(_session.TranslationState(section), section?.Language, asked, arrived, failed);

    // That a recap is translated and from which language, with a press between the translation and the
    // original, so a poor translation cannot hide what the recap said.
    private FrameworkElement? TranslationRow(TitleRecapSection? section, bool asked, bool arrived, bool failed,
        Action<bool> ask, string automationId)
    {
        var translation = _session.TranslationState(section);
        if (translation == null) return null;
        if (translation is "preparing" or "failed")
        {
            var status = Words(translation == "preparing"
                ? AppStrings.Get("web.player.companion.translation.translating", fallback: "Translating recap…")
                : AppStrings.Get("web.player.companion.translation.failed", fallback: "Couldn’t translate recap. Showing original."), 12, muted: true);
            status.Padding = new Thickness(0, 0, 0, 4);
            AutomationProperties.SetLiveSetting(status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
            return status;
        }
        if (translation != "ready" || section!.Language is not { Length: > 0 } language) return null;

        var showingOriginal = asked && arrived;
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        if (!showingOriginal)
        {
            var name = LanguageName(language);
            var from = Words(AppStrings.Get("web.player.companion.translation.from",
                new Dictionary<string, object?> { ["language"] = name }, $"Translated from {name}"), 12, muted: true);
            from.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(from);
        }
        var label = showingOriginal
            ? AppStrings.Get("web.player.companion.translation.showTranslation", fallback: "Show translation")
            : AppStrings.Get("web.player.companion.translation.showOriginal", fallback: "Show original");
        var link = Words(label, 12);
        link.TextDecorations = Windows.UI.Text.TextDecorations.Underline;
        var button = RowButton(link, new Thickness(4, 2, 4, 2), automationId);
        button.MinHeight = 24;
        button.HorizontalAlignment = HorizontalAlignment.Right;
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => ask(!showingOriginal);
        Grid.SetColumn(button, 1);
        row.Children.Add(button);
        var panel = new StackPanel();
        panel.Children.Add(row);
        if (asked && !showingOriginal && failed)
            panel.Children.Add(Words(AppStrings.Get("web.player.companion.translation.originalFailed", fallback: "Couldn’t load the original. Try again."), 12, muted: true));
        return panel;
    }

    private static string LanguageName(string tag)
    {
        string english;
        try { english = CultureInfo.GetCultureInfo(tag).EnglishName; }
        catch (CultureNotFoundException) { english = tag; }
        return AudioTrackDisplayText.LanguageName(tag, english);
    }

    // ----- Shared ---------------------------------------------------------------------------------------------------

    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

    private static TextBlock Words(string value, double size, bool muted = false) => new()
    {
        Text = value,
        FontSize = size,
        LineHeight = size * 1.45,
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        TextWrapping = TextWrapping.Wrap,
        TextReadingOrder = TextReadingOrder.DetectFromContent,
        FontFamily = (FontFamily)Application.Current.Resources["ThemeFontFamily"],
        Foreground = Brush(muted ? "SecondaryTextBrush" : "PrimaryTextBrush"),
    };

    private static Viewbox Icon(string data, double size, Brush brush, bool filled = false)
    {
        var path = WebUiIcon.CreatePath(data);
        path.Width = path.Height = 24;
        path.Stroke = brush;
        if (filled) path.Fill = brush;
        return new Viewbox { Width = size, Height = size, Child = path, VerticalAlignment = VerticalAlignment.Center };
    }

    private Button RowButton(UIElement content, Thickness padding, string automationId)
    {
        var button = new Button
        {
            Content = content,
            Style = (Style)Application.Current.Resources["GhostButtonStyle"],
            Padding = padding,
            MinHeight = 0,
            MinWidth = 0,
            // A row reads as text: the button style's medium weight would set it apart from the rows that are not.
            FontWeight = FontWeights.Normal,
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetAutomationId(button, automationId);
        _focusable[automationId] = button;
        return button;
    }
}
