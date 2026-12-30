using System.Text.RegularExpressions;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services.WatchCompanion;
using SiloPlayer.Services.PlaybackMenus;

namespace SiloPlayer.Services.Companion;

/// <summary>
/// "Ask": a question about the story so far, and an answer that rests on subtitle lines before the moment it was asked about.
/// The line beside Send says what is sent, and to where, before anything is. The question and the answer are only ever shown:
/// nothing here writes them anywhere.
/// </summary>
internal sealed partial class AskTabView : CompanionTabView
{
    /// <summary>A run of marks with the punctuation that closes their sentence, as the server writes them.</summary>
    [GeneratedRegex(@"((?:\[[0-9]+\])+\p{P}*)")]
    private static partial Regex Citation();
    [GeneratedRegex(@"\[([0-9]+)\]")]
    private static partial Regex Mark();

    private readonly WatchCompanionSession _session;
    private readonly Action<WatchAnswerSource> _playElsewhere;
    private readonly Grid _banner = new() { ColumnSpacing = 12, Padding = new Thickness(16, 0, 16, 8) };
    private readonly TextBlock _bannerText = CompanionParts.Small(), _empty = CompanionParts.Small(), _emptySkipped = CompanionParts.Small(), _question;
    private readonly Button _backToAsked, _send;
    private readonly StackPanel _intro = new() { Spacing = 8, Padding = new Thickness(16, 0, 16, 12) }, _asked = new() { Spacing = 8, Padding = new Thickness(0, 0, 0, 12) };
    private readonly CompanionNotice _notice = new();
    private readonly StackPanel _about = new() { Padding = new Thickness(16, 0, 16, 0) };
    private readonly TextBlock _answerLabel = CompanionParts.Small(), _coverage = CompanionParts.Small(), _skipped = CompanionParts.Small();
    private readonly RichTextBlock _answer;
    private readonly TextBlock _sourcesHeading = CompanionParts.Small();
    private readonly CompanionRows _sources = new();
    private readonly CompanionScroll _scroll;
    private readonly TextBlock _disclosure = CompanionParts.Small();
    private readonly TextBox _box;
    private readonly Dictionary<int, FrameworkElement> _sourceRows = [];
    private readonly Dictionary<int, List<Button>> _marks = [];
    private string _draft = "";
    private long _language = -1;
    private int? _lit;
    private (WatchAnswer? Answer, long TextVersion) _drawn;
    private WatchCompanionView? _view;

    internal AskTabView(WatchCompanionSession session, Action<WatchAnswerSource> playElsewhere)
    {
        _session = session;
        _playElsewhere = playElsewhere;

        _banner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _banner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _bannerText.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetLiveSetting(_bannerText, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        _banner.Children.Add(_bannerText);
        _backToAsked = PlaybackMenuStyle.Mini(new Button());
        _backToAsked.Click += (_, _) => session.Ask.BackToAsked();
        SetColumn(_backToAsked, 1);
        _banner.Children.Add(_backToAsked);
        Place(_banner, 0);

        _intro.Children.Add(_empty);
        _intro.Children.Add(_emptySkipped);
        _question = CompanionParts.Content("");
        _question.FontWeight = FontWeights.SemiBold;
        _question.Margin = new Thickness(16, 0, 16, 0);
        _about.Children.Add(_answerLabel); _about.Children.Add(_coverage); _about.Children.Add(_skipped);
        _answer = new RichTextBlock
        {
            FontSize = 15, LineHeight = 28, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, Foreground = PlaybackMenuStyle.Paper, Margin = new Thickness(16, 0, 16, 0),
            TextWrapping = TextWrapping.Wrap, TextReadingOrder = TextReadingOrder.DetectFromContent, TextAlignment = TextAlignment.DetectFromContent, IsTextSelectionEnabled = false,
            Visibility = Visibility.Collapsed,
        };
        // The app font reaches every TextBlock by its style; a RichTextBlock has none.
        if (Application.Current.Resources.TryGetValue("ContentControlThemeFontFamily", out var font) && font is FontFamily family) _answer.FontFamily = family;
        _sourcesHeading.FontWeight = FontWeights.SemiBold;
        _sourcesHeading.Margin = new Thickness(16, 4, 16, 2);
        AutomationProperties.SetHeadingLevel(_sourcesHeading, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level3);
        foreach (var part in new UIElement[] { _question, _about, _answer, _notice, _sourcesHeading, _sources.Host }) _asked.Children.Add(part);
        var body = new StackPanel();
        body.Children.Add(_intro); body.Children.Add(_asked);
        _scroll = Place(new CompanionScroll(body), 1);

        _box = Field();
        _send = CompanionParts.IconButton("arrow-up", "", session.Ask.Send);
        var pill = new Grid { Background = PlaybackMenuStyle.Hover, CornerRadius = new CornerRadius(22) };
        pill.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pill.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pill.Children.Add(_box);
        SetColumn(_send, 1);
        pill.Children.Add(_send);
        // The ring stands off the field on every side and is always there, so nothing moves when it lights.
        var ring = new Border { Margin = new Thickness(-4, 4, -4, -4), Padding = new Thickness(2), BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(26), BorderBrush = PlaybackMenuStyle.Clear, Child = pill };
        _box.GotFocus += (_, _) => ring.BorderBrush = PlaybackMenuStyle.Lamp();
        _box.LostFocus += (_, _) => ring.BorderBrush = PlaybackMenuStyle.Clear;
        var foot = new StackPanel();
        foot.Children.Add(_disclosure); foot.Children.Add(ring);
        var footer = CompanionParts.Footer(foot);
        footer.Padding = new Thickness(16, 8, 16, 8);
        Place(footer, 2);
        Relabel();
    }

    private TextBox Field()
    {
        var box = new TextBox
        {
            Height = 44, MinHeight = 44, MinWidth = 0, FontSize = 16, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(22),
            AcceptsReturn = false, TextWrapping = TextWrapping.NoWrap, TextReadingOrder = TextReadingOrder.DetectFromContent,
            // Nothing learns or keeps what was typed.
            IsSpellCheckEnabled = false, IsTextPredictionEnabled = false,
        };
        foreach (var key in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused", "TextControlBorderBrush",
            "TextControlBorderBrushPointerOver", "TextControlBorderBrushFocused" })
            box.Resources[key] = PlaybackMenuStyle.Clear;
        foreach (var key in new[] { "TextControlForeground", "TextControlForegroundPointerOver", "TextControlForegroundFocused" }) box.Resources[key] = PlaybackMenuStyle.Paper;
        foreach (var key in new[] { "TextControlPlaceholderForeground", "TextControlPlaceholderForegroundPointerOver", "TextControlPlaceholderForegroundFocused" })
            box.Resources[key] = PlaybackMenuStyle.Ash;
        box.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
        box.Foreground = PlaybackMenuStyle.Paper;
        // One line in the middle of the field, at every text size.
        void Centre() => box.Padding = new Thickness(16, Math.Max(0, (44 - 1.36 * box.FontSize) / 2), 4, 0);
        box.RegisterPropertyChangedCallback(Control.FontSizeProperty, (_, _) => Centre());
        Centre();
        // The field has one button, Send. The template's own clear button would stand beside it.
        box.Loaded += (_, _) => { if (Part(box, "DeleteButton") is { } clear) clear.MaxWidth = 0; };
        box.TextChanged += (_, _) =>
        {
            if (_draft == box.Text) return;
            var text = AskConversation.Cut(box.Text);
            if (text.Length < box.Text.Length)
            {
                // The change this makes comes back here with the text that fits.
                var caret = Math.Min(box.SelectionStart, text.Length);
                box.Text = text;
                box.SelectionStart = caret;
                return;
            }
            _draft = box.Text;
            _session.Ask.SetDraft(_draft);
        };
        box.KeyDown += (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Enter) return;
            args.Handled = true;
            _session.Ask.Send();
        };
        return box;
    }

    private static FrameworkElement? Part(DependencyObject root, string name)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is FrameworkElement element && element.Name == name) return element;
            if (Part(child, name) is { } found) return found;
        }
        return null;
    }

    private void Relabel()
    {
        _language = TextVersion;
        _box.PlaceholderText = WatchCompanionText.AskPlaceholder;
        AutomationProperties.SetName(_box, WatchCompanionText.AskPlaceholder);
        AutomationProperties.SetName(_send, WatchCompanionText.AskSend);
        CompanionParts.SetText(_answerLabel, WatchCompanionText.AskAnswerLabel);
        CompanionParts.SetText(_sourcesHeading, WatchCompanionText.AskSources);
        CompanionParts.SetText(_skipped, WatchCompanionText.AskSkippedEpisodes);
        CompanionParts.SetText(_emptySkipped, WatchCompanionText.AskSkippedEpisodes);
    }

    internal override void Apply(WatchCompanionView view)
    {
        if (view.Ask is not { } ask) return;
        _view = view;
        if (_language != TextVersion) Relabel();
        CompanionParts.SetText(_disclosure, WatchCompanionText.AskDisclosure(ask.Position));
        // Only a draft the session changed is written back: the viewer may be a letter ahead of the last one it was told.
        if (ask.Draft != _draft)
        {
            _draft = ask.Draft;
            _box.Text = ask.Draft;
        }
        // It keeps the focus while a question is out, so it is dimmed and does nothing instead of being disabled.
        _send.Opacity = ask.CanSend ? 1 : .42;

        var exchange = ask.Exchange;
        CompanionParts.Show(_intro, exchange == null);
        CompanionParts.Show(_asked, exchange != null);
        CompanionParts.SetText(_empty, WatchCompanionText.AskEmpty(ask.Position, view.Movie, view.LaterPart));
        CompanionParts.Show(_emptySkipped, !view.Movie);
        var replaying = exchange?.Response?.Sources.FirstOrDefault(source => source.N == exchange.Replay?.N);
        CompanionParts.Show(_banner, replaying != null);
        if (exchange == null) { Forget(); return; }
        if (replaying != null)
        {
            CompanionParts.SetText(_bannerText, WatchCompanionText.AskReplaying(exchange.At, replaying.StartSeconds));
            var back = WatchCompanionText.AskBackTo(exchange.At);
            if (_backToAsked.Content as string != back) _backToAsked.Content = back;
        }
        CompanionParts.SetText(_question, exchange.Question);
        ApplyAnswer(view, exchange, replaying?.N);
    }

    private void ApplyAnswer(WatchCompanionView view, AskExchange exchange, int? replaying)
    {
        var response = exchange.Response;
        if (!ReferenceEquals(_drawn.Answer, response) || _drawn.TextVersion != TextVersion)
        {
            if (!ReferenceEquals(_drawn.Answer, response)) { _lit = null; _scroll.ToTop(); }
            _drawn = (response, TextVersion);
            Draw(response?.Answer);
        }
        if (response == null)
        {
            CompanionParts.Show(_about, false);
            var (text, detail) = WatchCompanionText.AskState(exchange);
            _notice.Set(text, detail);
            ShowSources(false);
            return;
        }
        var unreadable = WatchCompanionText.AskUnreadable(response.Coverage);
        var coverage = unreadable == null ? WatchCompanionText.AskCoverage(response.Coverage, view.Movie) : "";
        var answered = unreadable == null && response.Answer != null;
        CompanionParts.Show(_about, answered || coverage.Length > 0);
        CompanionParts.Show(_answerLabel, answered);
        CompanionParts.SetText(_coverage, coverage);
        CompanionParts.Show(_coverage, coverage.Length > 0);
        CompanionParts.Show(_skipped, answered && !view.Movie);
        CompanionParts.Show(_answer, answered);
        _notice.Set(unreadable ?? (answered ? null : WatchCompanionText.AskNoAnswer(exchange.At, view.Movie, view.LaterPart)));

        var sources = answered ? response.Sources : [];
        ShowSources(sources.Count > 0);
        // Rows that changed are built again below and take their place here.
        foreach (var gone in _sourceRows.Keys.Except(sources.Select(source => source.N)).ToArray()) _sourceRows.Remove(gone);
        _sources.Set(sources, (source, _) => (source.N, source.Text, source.StartSeconds, source.FileId, view.CanSeek, view.InRoom, view.Movie,
            replaying == source.N, replaying == source.N || _lit == source.N, TextVersion), (source, _) => Source(source, view, replaying == source.N));
    }

    private void ShowSources(bool visible)
    {
        CompanionParts.Show(_sourcesHeading, visible);
        if (!visible) _sources.Clear();
    }

    private void Forget()
    {
        if (_drawn.Answer != null) { _drawn = (null, TextVersion); Draw(null); }
        _lit = null;
        _sourceRows.Clear();
        ShowSources(false);
        _notice.Set(null);
    }

    // -- The answer, with its marks --

    private void Draw(string? answer)
    {
        _answer.Blocks.Clear();
        _marks.Clear();
        CompanionParts.Show(_answer, false);
        if (string.IsNullOrEmpty(answer)) return;
        // The viewer's text size reaches every other text by the walk of the window, which passes a RichTextBlock over.
        _answer.FontSize = 15 * CompanionParts.TextScale;
        _answer.LineHeight = 28 * CompanionParts.TextScale;
        var paragraph = new Paragraph();
        // The marks run with the answer, which can be in a language of the other direction than the panel.
        var direction = StartsRightToLeft(answer) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        var pieces = Citation().Split(answer);
        for (var index = 0; index < pieces.Length; index++)
        {
            if (pieces[index].Length == 0) continue;
            if (index % 2 == 0) paragraph.Inlines.Add(new Run { Text = pieces[index] });
            else paragraph.Inlines.Add(new InlineUIContainer { Child = Marks(pieces[index], direction) });
        }
        _answer.Blocks.Add(paragraph);
    }

    /// <summary>The direction of the first letter, as <c>dir="auto"</c> takes it.</summary>
    private static bool StartsRightToLeft(string text)
    {
        foreach (var rune in text.EnumerateRunes())
            if (System.Text.Rune.IsLetter(rune)) return rune.Value is >= 0x0590 and <= 0x08FF or >= 0xFB1D and <= 0xFDFF or >= 0xFE70 and <= 0xFEFF or >= 0x10800 and <= 0x10FFF or >= 0x1E800 and <= 0x1EFFF;
        return false;
    }

    /// <summary>A mark never wraps away from the punctuation after it: they are one part of the line.</summary>
    private StackPanel Marks(string piece, FlowDirection direction)
    {
        // An inline part stands on the text's baseline; the marks belong on the middle of the line.
        var group = new StackPanel { Orientation = Orientation.Horizontal, Height = 24, FlowDirection = direction, RenderTransform = new TranslateTransform { Y = 6 } };
        foreach (Match pin in Mark().Matches(piece))
        {
            var digits = pin.Groups[1].Value;
            if (!int.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)) continue;
            // The lit fill is the mark's own content: a button keeps the fills it had when it was built.
            var face = new Border
            {
                CornerRadius = new CornerRadius(8), Padding = new Thickness(4, 0, 4, 0),
                Child = new TextBlock { Text = digits, FontSize = 12, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
            var mark = PlaybackMenuStyle.Mini(new Button { Content = face });
            mark.Height = 24; mark.MinHeight = 0; mark.MinWidth = 24; mark.Padding = new Thickness(0); mark.Margin = new Thickness(1, 0, 1, 0);
            mark.HorizontalContentAlignment = HorizontalAlignment.Stretch; mark.VerticalContentAlignment = VerticalAlignment.Stretch;
            AutomationProperties.SetName(mark, WatchCompanionText.AskShowSource(n));
            mark.Click += (_, _) => Light(n);
            Paint(mark, _lit == n);
            if (!_marks.TryGetValue(n, out var same)) _marks[n] = same = [];
            same.Add(mark);
            group.Children.Add(mark);
        }
        var closing = Mark().Replace(piece, "");
        if (closing.Length > 0)
            group.Children.Add(new TextBlock { Text = closing, FontSize = 15, Foreground = PlaybackMenuStyle.Paper, VerticalAlignment = VerticalAlignment.Center });
        return CompanionParts.Sized(group);
    }

    private static void Paint(Button mark, bool lit)
    {
        var face = (Border)mark.Content;
        face.Background = lit ? PlaybackMenuStyle.Paper : PlaybackMenuStyle.Clear;
        ((TextBlock)face.Child).Foreground = lit ? PlaybackMenuStyle.Ink : PlaybackMenuStyle.Paper;
        AutomationProperties.SetItemStatus(mark, lit ? AppText.Selected : "");
    }

    /// <summary>Lights a mark's source, brings it into view clear of both fades and moves the focus to it.</summary>
    private void Light(int n)
    {
        if (_view is not { } view || view.Ask?.Exchange is not { } exchange) return;
        _lit = n;
        foreach (var (number, marks) in _marks)
            foreach (var mark in marks) Paint(mark, number == n);
        ApplyAnswer(view, exchange, exchange.Response?.Sources.Any(source => source.N == exchange.Replay?.N) == true ? exchange.Replay?.N : null);
        // The row may just have been built again, lit: it takes the focus once it is in place.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_lit != n || !_sourceRows.TryGetValue(n, out var row)) return;
            row.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            if (row is not Control control) return;
            var tabStop = control.IsTabStop;
            control.IsTabStop = true;
            control.Focus(FocusState.Programmatic);
            if (!tabStop) control.LostFocus += Leave;
            void Leave(object sender, RoutedEventArgs args) { control.LostFocus -= Leave; control.IsTabStop = false; }
        });
    }

    // -- One cited line: its number, the whole quote, and where and when it is said --

    private FrameworkElement Source(WatchAnswerSource source, WatchCompanionView view, bool replaying)
    {
        var sameFile = _session.IsPlaying(source);
        var number = CompanionParts.When(source.N.ToString(System.Globalization.CultureInfo.InvariantCulture));
        number.Width = 16; number.TextAlignment = TextAlignment.Center; number.FontWeight = FontWeights.SemiBold;
        var quote = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        quote.Children.Add(CompanionParts.Content(source.Text));
        quote.Children.Add(CompanionParts.Small(WatchCompanionText.AskPlace(source, sameFile, view.Movie, replaying)));
        var icon = sameFile && view.CanSeek ? "rotate-ccw" : !sameFile && !view.InRoom ? "play" : null;

        var content = new Grid { ColumnSpacing = 12 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.Children.Add(number);
        SetColumn(quote, 1); content.Children.Add(quote);
        if (icon != null)
        {
            var action = CompanionParts.Icon(icon, 16, PlaybackMenuStyle.Ash);
            SetColumn(action, 2); content.Children.Add(action);
        }

        var lit = replaying || _lit == source.N;
        Control row;
        if (icon == null)
        {
            // Nothing to press. It can still take the focus from its mark, and only from it.
            row = new ContentControl
            {
                Content = CompanionParts.TextRow(content), IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, UseSystemFocusVisuals = true,
                FocusVisualPrimaryBrush = PlaybackMenuStyle.Lamp(), FocusVisualMargin = new Thickness(6, 0, 6, 0),
            };
            if (lit && ((ContentControl)row).Content is Border shade) { shade.Background = PlaybackMenuStyle.Hover; shade.CornerRadius = new CornerRadius(10); }
            AutomationProperties.SetName(row, source.Text);
        }
        else
        {
            var button = CompanionParts.Row(new Button(), content, () => { if (sameFile) _session.Ask.Replay(source); else _playElsewhere(source); },
                sameFile ? WatchCompanionText.Replay(Math.Max(0, source.StartSeconds - AskConversation.ReplayLeadSeconds), source.Text) : WatchCompanionText.AskPlay(source));
            if (lit) PlaybackMenuStyle.Paint(button, PlaybackMenuStyle.Hover, PlaybackMenuStyle.Hover, PlaybackMenuStyle.Paper);
            row = button;
        }
        if (lit) AutomationProperties.SetItemStatus(row, AppText.Selected);
        _sourceRows[source.N] = row;
        return row;
    }

    internal override void Reset()
    {
        _lit = null;
        foreach (var mark in _marks.Values.SelectMany(marks => marks)) Paint(mark, false);
        _scroll.ToTop();
    }

    private static class AppText
    {
        internal static string Selected => SiloPlayer.Core.Localization.AppStrings.Get("web.player.quality.selected", fallback: "Selected");
    }
}
