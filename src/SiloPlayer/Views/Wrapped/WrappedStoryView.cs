using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Wrapped;
using SiloPlayer.Services;
using Windows.System;
using Windows.UI.Core;
using static SiloPlayer.Views.WrappedStory.WrappedUi;

namespace SiloPlayer.Views.WrappedStory;

/// <summary>Whose year a story tells: the profile's own, or the whole server's.</summary>
public abstract class WrappedStorySource
{
    public abstract string Title { get; }
    /// <summary>Shows the profiles behind a year outside the story, which closes for it; null where there are none to show.</summary>
    public virtual Action<int>? OpenPeople => null;
    /// <summary>Reads one year. What comes back words its scenes, again when the interface language changes.</summary>
    public abstract Task<Func<IReadOnlyList<WrappedScene>>> ReadAsync(int year, string tz, CancellationToken ct);

    public static WrappedDates Dates()
    {
        var settings = App.Services.GetService<SettingsService>()?.Load();
        return new(settings?.UiDateFormat, settings?.UiTimeFormat);
    }
}

/// <summary>Silo Wrapped for the profile that opened it.</summary>
public sealed class PersonalWrappedSource(WrappedApi api, WrappedAccess access) : WrappedStorySource
{
    public override string Title => WrappedScenes.Title;

    public override async Task<Func<IReadOnlyList<WrappedScene>>> ReadAsync(int year, string tz, CancellationToken ct)
    {
        var report = await api.GetReportAsync(access, year, tz, ct);
        return () => WrappedScenes.For(report, year, Dates());
    }
}

/// <summary>
/// The full-window story (official <c>WrappedStory.tsx</c>): its header with the year, one scene at a time, and the foot with the
/// way through them. It is read once for each year and stays as it was read until it is closed.
/// </summary>
public sealed partial class WrappedStoryView : UserControl
{
    private readonly WrappedStorySource _source;
    private readonly WrappedArtwork _artwork;
    private readonly string _tz;
    private readonly Action _close;
    private readonly ScrollViewer _scroller;
    private readonly Grid _story;
    private readonly Border _paper = new(), _glow = new();
    private readonly Grid _stage = new();
    private readonly Grid _header, _footer;
    private readonly Image _mark;
    private readonly TextBlock _title, _zone;
    private readonly ComboBox _years;
    private readonly Button _cross, _previous, _next;
    private readonly Grid _progress = new();
    private readonly WrappedSceneMemory _memory = new();
    private WrappedMetrics? _metrics;
    private CancellationTokenSource? _load;
    private Func<IReadOnlyList<WrappedScene>>? _words;
    private bool _failed, _redraw, _retired;
    private Canvas? _still;

    public WrappedStoryView(WrappedStorySource source, SiloApiClient client, int year, int currentYear, string tz, Action close)
    {
        (_source, _artwork, _tz, _close, Year) = (source, new(client), tz, close, year);
        IsTabStop = true;
        UseSystemFocusVisuals = false;
        TabFocusNavigation = KeyboardNavigationMode.Cycle;

        _mark = Hidden(new Image { Source = new Microsoft.UI.Xaml.Media.Imaging.SvgImageSource(new Uri("ms-appx:///Assets/Icons/silo-mark-flat.svg")), Stretch = Stretch.Uniform, FlowDirection = FlowDirection.LeftToRight });
        _title = Text("", 16, 800, spacing: -.04);
        _title.VerticalAlignment = VerticalAlignment.Center;
        _years = Years(year, currentYear);
        _cross = MakeButton(Icon("x", 21.6, Ink), primary: false, 24, 16);
        _cross.Click += (_, _) => _close();
        _header = new() { ColumnSpacing = 10.4 };
        foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }) _header.ColumnDefinitions.Add(new() { Width = width });
        Place(_header, _mark, _title, _years, _cross);
        var stripe = Hidden(new Rectangle { Height = 2.5, Fill = Stripe(), Opacity = .55, VerticalAlignment = VerticalAlignment.Bottom });
        var hairline = Hidden(new Rectangle { Height = 1, Fill = Theme("BorderBrush"), VerticalAlignment = VerticalAlignment.Bottom });
        var head = new Grid { Children = { _header, hairline, stripe } };

        _zone = Text(tz, 12.8, 600, Quiet);
        _zone.FlowDirection = FlowDirection.LeftToRight;
        _zone.VerticalAlignment = VerticalAlignment.Center;
        _zone.HorizontalAlignment = HorizontalAlignment.Left;
        _previous = MakeButton(Icon("left", 21.6, Ink), primary: false, 27, 16);
        _previous.Click += (_, _) => GoTo(Index - 1);
        _next = MakeButton(Icon("right", 21.6, Theme("AccentForegroundBrush")), primary: true, 27, 16);
        _next.Click += (_, _) => GoTo(Index == Scenes.Count - 1 ? 0 : Index + 1);
        _progress.VerticalAlignment = VerticalAlignment.Center;
        _footer = new() { ColumnSpacing = 10.4 };
        foreach (var width in new[] { new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto, GridLength.Auto }) _footer.ColumnDefinitions.Add(new() { Width = width });
        Place(_footer, _zone, _progress, _previous, _next);

        _story = new() { Children = { _paper, _glow, _stage, head, _footer } };
        foreach (var height in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) _story.RowDefinitions.Add(new() { Height = height });
        Grid.SetRowSpan(Hidden(_paper), 3);
        Grid.SetRowSpan(Hidden(_glow), 3);
        Grid.SetRow(_stage, 1);
        Grid.SetRow(_footer, 2);
        // Stills and films reach past the scene; the story ends with the window.
        _story.SizeChanged += (_, args) =>
        {
            _story.Clip = new() { Rect = new(0, 0, args.NewSize.Width, args.NewSize.Height) };
            _paper.Background = CssGradient(145, args.NewSize.Width, args.NewSize.Height, (0, Navy), (.7, Night));
        };
        Content = _scroller = new() { Content = _story, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = false };
        AutomationProperties.SetLiveSetting(_stage, AutomationLiveSetting.Polite);

        SizeChanged += (_, args) => Fit(args.NewSize.Width, args.NewSize.Height);
        KeyDown += OnKeyDown;
        Loaded += OnFirstLoaded;
        AppLocalization.Register(this, Word);
        Word();
    }

    public int Year { get; private set; }
    public int Index { get; private set; }
    public IReadOnlyList<WrappedScene> Scenes { get; private set; } = [];
    /// <summary>The read of the shown year; it ends without an exception whatever became of it.</summary>
    public Task Reading { get; private set; } = Task.CompletedTask;
    public bool Failed => _failed;
    /// <summary>What stands in the scene now.</summary>
    public FrameworkElement? Shown { get; private set; }
    public ComboBox YearChoice => _years;
    public Button PreviousButton => _previous;
    public Button NextButton => _next;
    public Button CloseButton => _cross;

    public static bool Modified()
    {
        static bool Down(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
        return Down(VirtualKey.Control) || Down(VirtualKey.Menu) || Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows);
    }

    /// <summary>The story is closed: nothing it still waits for is shown.</summary>
    public void Retire()
    {
        _retired = true;
        _load?.Cancel();
        _words = null;
        Scenes = [];
        Shown = null;
        SaveButton = null;
        _still = null;
        _stage.Children.Clear();
        _tickets.Clear();
        _artwork.Clear();
    }

    private static void Place(Grid row, params FrameworkElement[] elements)
    {
        for (var column = 0; column < elements.Length; column++)
        {
            Grid.SetColumn(elements[column], column);
            row.Children.Add(elements[column]);
        }
    }

    private ComboBox Years(int year, int currentYear)
    {
        var box = new ComboBox
        {
            Style = (Style)Application.Current.Resources["DefaultComboBoxStyle"], FontWeight = Weight(700), FontFamily = (FontFamily)Application.Current.Resources["ThemeFontFamily"],
            BorderThickness = new(1), MinWidth = 0, VerticalContentAlignment = VerticalAlignment.Center, FlowDirection = FlowDirection.LeftToRight,
        };
        Dress(box, "ComboBox", Solid(Microsoft.UI.Colors.Transparent), Theme("SurfaceHoverBrush"), Ink, Solid(Hairline));
        box.Resources["ComboBoxBackgroundFocused"] = Solid(Microsoft.UI.Colors.Transparent);
        box.Resources["ComboBoxForegroundFocused"] = Ink;
        box.Resources["ComboBoxForegroundFocusedPressed"] = Ink;
        box.Resources["ComboBoxDropDownGlyphForeground"] = Ink;
        FocusRing(box);
        foreach (var choice in new[] { currentYear, currentYear - 1 }.Append(year).Distinct())
        {
            var item = new ComboBoxItem { Content = WrappedFormat.Number(choice), Tag = choice, Style = (Style)Application.Current.Resources["DefaultComboBoxItemStyle"] };
            foreach (var state in new[] { "PointerOver", "Pressed", "Selected", "SelectedUnfocused", "SelectedPointerOver", "SelectedPressed" }) item.Resources["ComboBoxItemBackground" + state] = Theme("SurfaceHoverBrush");
            item.Resources["ComboBoxItemPillFillBrush"] = Theme("AccentBrush");
            box.Items.Add(item);
        }
        box.SelectedIndex = box.Items.Cast<ComboBoxItem>().ToList().FindIndex(item => (int)item.Tag == year);
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedItem is not ComboBoxItem { Tag: int chosen } || chosen == Year) return;
            Year = chosen;
            Index = 0;
            _memory.Month = null;
            Read();
        };
        return box;
    }

    private void OnFirstLoaded(object sender, RoutedEventArgs args)
    {
        Loaded -= OnFirstLoaded;
        Read();
    }

    // ----- Reading -------------------------------------------------------------------------------------------------------

    private void Read()
    {
        if (_retired) return;
        _load?.Cancel();
        _load = new();
        (_words, _failed, Scenes) = (null, false, []);
        Show(enter: true);
        Reading = ReadAsync(_load.Token);
    }

    private async Task ReadAsync(CancellationToken ct)
    {
        try
        {
            var words = await _source.ReadAsync(Year, _tz, ct);
            if (ct.IsCancellationRequested || _retired) return;
            Scenes = words();
            _words = words;
        }
        catch (Exception error)
        {
            if (ct.IsCancellationRequested || _retired) return;
            // Only what kind of failure: the report itself never reaches a log.
            LocalLog.AppendLine("errors.txt", $"wrapped_read_failed | type={error.GetType().Name} | status={(error as ApiException)?.StatusCode}");
            _failed = true;
        }
        Show(enter: true);
    }

    private void Word()
    {
        _title.Text = _source.Title;
        AutomationProperties.SetName(this, _source.Title);
        AutomationProperties.SetName(_years, WrappedFormat.T("web.wrapped.year", "Wrapped year"));
        AutomationProperties.SetName(_cross, WrappedFormat.T("web.ui.close", "Close"));
        AutomationProperties.SetName(_previous, WrappedFormat.T("web.wrapped.previous", "Previous scene"));
        if (_words != null) Scenes = _words();
        if (_metrics != null) Show(enter: false);
    }

    // ----- Size ----------------------------------------------------------------------------------------------------------

    private void Fit(double width, double height)
    {
        if (width <= 0 || height <= 0) return;
        var rem = 16 * (App.Services.GetService<AccessibilityService>()?.TextScaleFactor ?? 1);
        var first = _metrics == null;
        var m = _metrics = new(width, height, rem);
        _story.MinHeight = height;
        _story.Width = width;
        var size = m.Clamp(1, 1.6 * m.Unit, 1.45);
        (_title.FontSize, _title.LineHeight) = (size, 1.35 * size);
        _mark.Height = (m.Narrow ? 1.5 : 2) * rem;
        _mark.Width = _mark.Height * 266.2084 / 855.3524;
        _header.ColumnSpacing = (m.Narrow ? .5 : .65) * rem;
        var space = m.Clamp(.25, 1.8 * m.Tall, 1.5);
        _header.Padding = m.Narrow ? new(0, .3 * rem, 0, .75 * rem) : new(0, space, 0, space);
        ((Grid)_header.Parent).Margin = new(m.Edge, rem, m.Edge, 0);
        var control = 2.9 * rem;
        (_years.Height, _years.MinHeight, _years.CornerRadius, _years.Padding, _years.FontSize) = (control, control, new(control / 2), new(rem, 0, .25 * rem, 0), rem);
        Round(_cross, control);
        _footer.Margin = new(m.Edge, rem, m.Edge, 1.5 * rem);
        _footer.ColumnSpacing = (m.Narrow ? .35 : .65) * rem;
        _zone.FontSize = (m.Narrow ? .72 : .8) * rem;
        _zone.LineHeight = 1.35 * _zone.FontSize;
        _zone.MaxWidth = m.Narrow ? .32 * m.Frame : double.PositiveInfinity;
        Round(_previous, (m.Narrow ? 3 : 3.4) * rem);
        Round(_next, (m.Narrow ? 3 : 3.4) * rem);
        _progress.ColumnSpacing = (m.Narrow ? .2 : .35) * rem;
        _progress.Width = Math.Min(30 * m.Unit, 22 * rem);
        _progress.Margin = new((m.Narrow ? .4 : 1) * rem, 0, (m.Narrow ? .4 : 1) * rem, 0);
        if (first) { Show(enter: true); return; }
        if (_redraw) return;
        _redraw = true;
        DispatcherQueue.TryEnqueue(() => { _redraw = false; if (!_retired) Show(enter: false); });
    }

    private static void Round(Button button, double size)
    {
        (button.Width, button.Height, button.CornerRadius, button.Padding) = (size, size, new(size / 2), new(0));
    }

    // ----- Going through the scenes --------------------------------------------------------------------------------------

    public void GoTo(int index)
    {
        if (Scenes.Count == 0) return;
        index = Math.Clamp(index, 0, Scenes.Count - 1);
        // Leaving a focused control of the scene, or disabling Previous, must not send the focus out of the story.
        if (index == 0 || Holds(_stage)) Focus(FocusState.Programmatic);
        if (index == Index) return;
        Index = index;
        _scroller.ChangeView(null, 0, null, disableAnimation: true);
        Show(enter: true);
        Announce();
    }

    private bool Holds(DependencyObject container)
    {
        if (XamlRoot == null) return false;
        for (var at = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject; at != null; at = VisualTreeHelper.GetParent(at))
            if (ReferenceEquals(at, container)) return true;
        return false;
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || Modified()) return;
        if (args.Key == VirtualKey.Escape)
        {
            if (_years.IsDropDownOpen) return;
            args.Handled = true;
            _close();
            return;
        }
        if (args.Key is not (VirtualKey.Left or VirtualKey.Right) || _years.IsDropDownOpen || Holds(_years)) return;
        args.Handled = true;
        GoTo(Index + ((args.Key == VirtualKey.Right) != AppStrings.IsRightToLeft ? 1 : -1));
    }

    private void Announce()
    {
        if (Scenes.Count == 0 || (FrameworkElementAutomationPeer.FromElement(this) ?? FrameworkElementAutomationPeer.CreatePeerForElement(this)) is not { } peer) return;
        peer.RaiseNotificationEvent(AutomationNotificationKind.ActionCompleted, AutomationNotificationProcessing.MostRecent, Scenes[Index].Body.Heading + ". " + Step(), "wrapped-scene");
    }

    private string Step() => WrappedFormat.T("web.wrapped.step", $"Scene {Index + 1} of {Scenes.Count}", ("current", Index + 1), ("total", Scenes.Count));

    // ----- Drawing -------------------------------------------------------------------------------------------------------

    private void Show(bool enter)
    {
        if (_metrics is not { } m || _retired) return;
        Index = Math.Min(Index, Math.Max(0, Scenes.Count - 1));
        var scene = Scenes.Count > 0 ? Scenes[Index] : null;
        var focused = !enter && Holds(_stage);
        DrawFoot();
        var id = scene?.Id ?? "time";
        _glow.Background = Glow(WrappedMetrics.LightSide(id), .52, Fade(WrappedMetrics.Light(id) switch { "orange" => Orange, "red" => Red, _ => Blue }, .18));

        var padding = m.StagePadding(id);
        var frame = new Grid { Width = m.Frame, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, padding, 0, padding) };
        var still = _still = new Canvas();
        var art = new Canvas();
        frame.Children.Add(Hidden(still));
        frame.Children.Add(Hidden(art));
        var factory = Factory(m, enter, scene);
        var picture = scene == null ? null : _artwork.Get(scene.Backdrop, StillWidth(m));
        var content = scene != null ? factory.Build(scene, picture != null) : _failed ? Failure(m) : Text(WrappedFormat.T("web.ui.loading", "Loading..."), m.Paragraph, 550, Soft, spacing: -.025);
        frame.Children.Add(content);
        Shown = frame;
        if (scene != null && scene.Body is not WrappedRhythmBody { Interactive: true }) SetStill(picture, m, scene, enter);
        var drawn = false;
        frame.SizeChanged += (_, args) =>
        {
            foreach (var layer in still.Children.OfType<FrameworkElement>()) Center(layer, args.NewSize.Width, args.NewSize.Height, m);
            if (scene == null || picture != null) return;
            (drawn ? Factory(m, false, scene) : factory).Draw(scene, art, args.NewSize.Width, args.NewSize.Height);
            drawn = true;
        };
        if (enter && scene != null)
        {
            var rise = new TranslateTransform();
            frame.RenderTransform = rise;
            WrappedMotion.Run(frame, WrappedMotion.Slow, WrappedMotion.Out, 0, WrappedMotion.Opacity(frame), new WrappedMotion.Track(rise, "Y", 12, 0, value => rise.Y = value));
        }
        _stage.Children.Clear();
        _stage.Children.Add(frame);
        AutomationProperties.SetName(_stage, scene?.Body.Heading ?? "");
        if (focused) Focus(FocusState.Programmatic);
        if (scene != null && enter) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => ReadAhead(m));
    }

    private WrappedSceneFactory Factory(WrappedMetrics m, bool enter, WrappedScene? scene) => new(m, _artwork, enter, _memory)
    {
        Finale = Finale,
        OpenPeople = _source.OpenPeople is { } open ? () => { var year = Year; _close(); open(year); } : null,
        // The month's own still lies behind the months.
        ShowStill = url => { if (scene != null && _still != null) SetStill(_artwork.Get(url, StillWidth(m)), m, scene, fade: true); },
    };

    /// <summary>The next scene's pictures, so that it comes in whole.</summary>
    private void ReadAhead(WrappedMetrics m)
    {
        if (_retired || !ReferenceEquals(m, _metrics) || Index + 1 >= Scenes.Count) return;
        var next = Scenes[Index + 1];
        try
        {
            _ = _artwork.Get(next.Backdrop, StillWidth(m));
            new WrappedSceneFactory(m, _artwork, false, new() { Month = _memory.Month }) { Finale = Finale }.Build(next, true);
            var near = Scenes.Skip(Index - 1).Take(3).SelectMany(scene => scene.Body is WrappedRhythmBody rhythm ? rhythm.Months.Select(month => month.Winner?.BackdropUrl) : [scene.Backdrop]);
            _artwork.Keep(near.OfType<string>().ToHashSet(), 600);
        }
        catch (Exception error)
        {
            // Speculative drawing runs on the dispatcher, outside the report read.
            LocalLog.AppendLine("errors.txt", $"wrapped_preload_failed | type={error.GetType().Name}");
        }
    }

    private double StillWidth(WrappedMetrics m) => Math.Max(640, Math.Min(Math.Max(m.Width, 1.36 * m.Height * 16 / 9), 1920 / (XamlRoot?.RasterizationScale ?? 1)));

    private FrameworkElement Failure(WrappedMetrics m)
    {
        var stack = new StackPanel();
        var heading = Text(WrappedFormat.T("web.wrapped.error", "Couldn\u2019t load Wrapped."), m.Heading, 650, line: 1.12, spacing: -.025);
        stack.Children.Add(heading);
        var retry = MakeButton(WrappedFormat.T("common.retry", "Retry"), primary: false, 1.45 * m.Rem, m.Rem);
        (retry.Height, retry.Padding, retry.Margin, retry.HorizontalAlignment) = (2.9 * m.Rem, new(1.5 * m.Rem, 0, 1.5 * m.Rem, 0), new(0, 2 * m.Rem, 0, 0), HorizontalAlignment.Left);
        retry.Click += (_, _) => { Focus(FocusState.Programmatic); Read(); };
        stack.Children.Add(retry);
        return stack;
    }

    private void DrawFoot()
    {
        var many = Scenes.Count > 1;
        var last = Index == Scenes.Count - 1;
        // Their room is kept while the year is read.
        foreach (var part in new FrameworkElement[] { _progress, _previous, _next }) part.Opacity = many ? 1 : 0;
        foreach (var button in new[] { _previous, _next }) button.IsTabStop = button.IsHitTestVisible = many;
        _previous.IsEnabled = Index > 0;
        _previous.Opacity = !many ? 0 : Index > 0 ? 1 : .35;
        _next.Content = Icon(last && many ? "replay" : "right", 1.35 * (_metrics?.Rem ?? 16), Theme("AccentForegroundBrush"));
        AutomationProperties.SetName(_next, last ? WrappedFormat.T("web.wrapped.replay", "Replay") : WrappedFormat.T("web.wrapped.next", "Next scene"));
        if (!many) return;
        if (_progress.Children.Count != Scenes.Count)
        {
            _progress.Children.Clear();
            _progress.ColumnDefinitions.Clear();
            for (var step = 0; step < Scenes.Count; step++)
            {
                _progress.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
                var part = new Border { Height = 4.8, MinWidth = 2, CornerRadius = new(2.4) };
                Grid.SetColumn(part, step);
                _progress.Children.Add(part);
            }
        }
        var line = Solid(Hairline);
        for (var step = 0; step < Scenes.Count; step++) ((Border)_progress.Children[step]).Background = step <= Index ? Ink : line;
        AutomationProperties.SetName(_progress, Step());
    }

    // ----- The still behind a scene --------------------------------------------------------------------------------------

    private void SetStill(WrappedArtwork.Picture? picture, WrappedMetrics m, WrappedScene scene, bool fade)
    {
        if (_still is not { } canvas) return;
        var before = canvas.Children.ToList();
        void Drop() { foreach (var old in before) canvas.Children.Remove(old); }
        if (picture == null)
        {
            if (before.Count > 0) Drop();
            return;
        }
        if (before.OfType<FrameworkElement>().LastOrDefault() is { } shown && ReferenceEquals(shown.Tag, picture)) return;
        var layer = new Grid { Width = m.Width, Height = 1.36 * m.Height, Tag = picture };
        var image = new Border { Background = new ImageBrush { ImageSource = picture.Source, Stretch = Stretch.UniformToFill }, FlowDirection = FlowDirection.LeftToRight };
        layer.Children.Add(image);
        // The side the words stand on is the darker one; a scene that fills the width is shaded evenly.
        layer.Children.Add(new Rectangle { Fill = WrappedMetrics.EvenShade(scene.Id) ? Solid(Fade(Night, .78)) : Gradient(new(0, 0), new(1, 0), (.12, Fade(Night, .94)), (.55, Fade(Night, .72)), (1, Fade(Night, .38))) });
        layer.Children.Add(new Rectangle { Fill = Gradient(new(0, 0), new(0, 1), (.55, Fade(Night, 0)), (.88, Night)) });
        canvas.Children.Add(layer);
        if (canvas.ActualHeight > 0) Center(layer, canvas.ActualWidth, canvas.ActualHeight, m);
        if (picture.Ready)
        {
            if (fade && before.Count == 0) WrappedMotion.Run(layer, WrappedMotion.Glacial, WrappedMotion.Out, 0, WrappedMotion.Opacity(image));
            Drop();
            return;
        }
        image.Opacity = 0;
        _ = RevealAsync();
        async Task RevealAsync()
        {
            var loaded = await picture.Loaded;
            if (_retired || !ReferenceEquals(canvas, _still) || !canvas.Children.Contains(layer)) return;
            // The last layer is the current request. A late answer must not replace a newer month.
            if (!ReferenceEquals(canvas.Children.LastOrDefault(), layer)) { canvas.Children.Remove(layer); return; }
            if (!loaded)
            {
                if (scene.Body is WrappedRhythmBody { Interactive: true }) canvas.Children.Clear();
                else Show(enter: false);
                return;
            }
            if (WrappedMotion.Enabled) image.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(WrappedMotion.Glacial) };
            image.Opacity = 1;
            Drop();
        }
    }

    private static void Center(FrameworkElement layer, double width, double height, WrappedMetrics m)
    {
        Canvas.SetLeft(layer, (width - m.Width) / 2);
        Canvas.SetTop(layer, height / 2 - .68 * m.Height);
    }
}
