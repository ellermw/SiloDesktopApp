using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Services;
using SiloPlayer.Services.PlaybackMenus;
using Windows.System;
using Windows.UI.Core;

namespace SiloPlayer.Controls.Live;

/// <summary>What the player gives its channel list.</summary>
internal sealed class ChannelListSetup
{
    internal required TvReadCoordinator Reads { get; init; }
    internal required ChannelListOptions Options { get; init; }
    internal required string? ProfileId { get; init; }
    internal required Func<LiveTimeText> Times { get; init; }
    internal required Action<string> Pick { get; init; }
    internal required Action<string, DateTimeOffset> ShowInGuide { get; init; }
    internal required Action Close { get; init; }
}

/// <summary>
/// The lineup as a list beside the picture (WebUI <c>ChannelTray.tsx</c>): a search, the groups, and every channel with what it
/// shows now. How it reads and moves is <see cref="ChannelListModel"/>'s; this draws it and hands it the keys.
/// </summary>
internal sealed class ChannelListPanel : UserControl, IChannelListView, IDisposable
{
    private static readonly TimeSpan ClockStep = TimeSpan.FromSeconds(20);
    // The height of a chip's text at the normal text size.
    private const double ChipLine = 19;

    private readonly ChannelListSetup _setup;
    private readonly ChannelListModel _model;
    private readonly ChannelListLook _look;
    private readonly ChannelListRows _rows;
    private readonly ChannelListPickerView _picker;
    private readonly double _textScale;
    private readonly DispatcherTimer _clock = new() { Interval = ClockStep };
    private readonly IDisposable _language;

    private readonly TextBlock _title = HudColors.Text(16, FontWeights.SemiBold, 24);
    private readonly TextBlock _number = HudColors.Text(18, FontWeights.SemiBold, 28).Tabular();
    private readonly Border _numberChip;
    private readonly HudButton _close = new() { Width = 44, Height = 44, CornerRadius = new(22), HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly Grid _header, _body, _listArea, _searchRow;
    private readonly TextBox _search;

    // The groups: a wrapping row of chips above the list, or a column beside it.
    private readonly Border _groups = new() { BorderBrush = HudColors.Hairline };
    private readonly ScrollViewer _groupScroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly WrapPanel _chipRow = new() { HorizontalSpacing = 6, VerticalSpacing = 6 };
    private readonly StackPanel _chipColumn = new() { Spacing = 2 };
    private readonly Dictionary<string, GroupChip> _chips = new(StringComparer.Ordinal);
    private readonly GroupChip _more;

    private readonly TextBlock _checking = HudColors.Text(14, lineHeight: 20, ash: true, lines: 2);
    private readonly PageFailure _previousFailed, _nextFailed;
    private readonly CenteredWrapPanel _empty = new() { HorizontalSpacing = 8, VerticalSpacing = 8, Margin = new(20, 32, 20, 32), VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock _emptyText = HudColors.Text(14, lineHeight: 20, ash: true, lines: 3);
    private readonly HudButton _clearSearch, _retry;

    private double _windowWidth, _windowHeight;
    private bool _wide, _byKeys, _started, _disposed;

    internal ChannelListPanel(ChannelListSetup setup)
    {
        _setup = setup;
        _textScale = App.Services.GetService<AccessibilityService>()?.TextScaleFactor ?? 1;
        // Digits typed while watching came from the keyboard: the row they lead to shows that it has the focus.
        _byKeys = !string.IsNullOrEmpty(setup.Options.InitialNumber);
        _model = new(setup.Reads, this, setup.Options with { RowHeight = 64 * _textScale }, Post);
        _look = new()
        {
            CurrentId = setup.Options.CurrentId, ProfileId = setup.ProfileId, Clock = setup.Reads.Clock, Times = setup.Times(), Now = setup.Reads.Clock.Now,
            ShowsInGuide = setup.Options.CanShowInGuide, Lamp = PlaybackMenuStyle.Lamp(),
        };

        _numberChip = new Border { Background = HudColors.Hover, CornerRadius = new(12), Padding = new(12, 4, 12, 4), VerticalAlignment = VerticalAlignment.Center, Child = _number };
        _number.FlowDirection = FlowDirection.LeftToRight;
        AutomationProperties.SetLiveSetting(_number, AutomationLiveSetting.Polite);
        _close.Content = LiveIcon.Create("x", 22, HudColors.Paper);
        _close.Click += (_, _) => setup.Close();
        _title.VerticalAlignment = VerticalAlignment.Center;
        _header = LiveUi.Columns(8, LiveUi.Star, LiveUi.Auto, LiveUi.Auto);
        _header.Children.Add(_title);
        _header.Children.Add(_numberChip.At(column: 1));
        _header.Children.Add(_close.At(column: 2));

        (var field, _search) = HudSearchField.Create(16);
        _search.MaxLength = TvListFilter.SearchMaxLength;
        // While the text changes, not after: the model never answers with a text the box is already past.
        _search.TextChanging += (_, _) => _model.SetSearch(_search.Text);
        _search.PreviewKeyDown += OnSearchKey;
        _searchRow = new Grid { Children = { field } };

        _more = new GroupChip(ChannelListModel.PickerKey, "list-filter");
        _more.Click += (_, _) => _model.TogglePicker();
        _groups.Child = _groupScroll;
        _groups.PreviewKeyDown += OnGroupKey;
        // A second line of chips, as the collections are read: the rows below it do not move for it.
        _groups.SizeChanged += (_, args) =>
        {
            var sameWidth = args.NewSize.Width == args.PreviousSize.Width;
            if (!_wide && sameWidth && args.PreviousSize.Height > 0) _rows!.StartLower(args.NewSize.Height - args.PreviousSize.Height);
        };

        _rows = new(_look, _model.RowHeight);
        _rows.ViewMoved += _model.ViewMoved;
        _rows.RowFocused += item =>
        {
            _model.RowFocused(item.Channel.Id);
            _rows.SetActive(_model.ActiveIndex);
        };
        _rows.RowPressed += _model.Pick;
        _rows.PreviewKeyDown += OnRowKey;
        _rows.CharacterReceived += OnRowCharacter;
        _picker = new(14, _textScale, _model.ChooseGroup) { Visibility = Visibility.Collapsed };

        _checking.TextAlignment = _emptyText.TextAlignment = TextAlignment.Center;
        _checking.Margin = new(20, 8, 20, 8);
        // As high as the button that can follow it, so the two stand on one line.
        _emptyText.Padding = new(0, 7, 0, 7);
        AutomationProperties.SetLiveSetting(_checking, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(_emptyText, AutomationLiveSetting.Polite);
        _previousFailed = new(() => _model.RetryPage(next: false));
        _nextFailed = new(() => _model.RetryPage(next: true));
        _clearSearch = HudButton.Small("", _model.ClearSearch);
        _retry = HudButton.Small("", _model.Retry);
        foreach (var part in new FrameworkElement[] { _emptyText, _clearSearch, _retry }) _empty.Children.Add(part);
        _listArea = new Grid();
        foreach (var height in new[] { LiveUi.Auto, LiveUi.Auto, LiveUi.Star, LiveUi.Auto }) _listArea.RowDefinitions.Add(new() { Height = height });
        _listArea.Children.Add(_checking);
        _listArea.Children.Add(_previousFailed.At(1));
        _listArea.Children.Add(_rows.At(2));
        _listArea.Children.Add(_empty.At(2));
        _listArea.Children.Add(_nextFailed.At(3));
        Grid.SetRowSpan(_picker, 4);
        _listArea.Children.Add(_picker);

        _body = new Grid();
        _body.RowDefinitions.Add(new() { Height = LiveUi.Auto });
        _body.RowDefinitions.Add(new() { Height = LiveUi.Star });
        _body.ColumnDefinitions.Add(new() { Width = LiveUi.Auto });
        _body.ColumnDefinitions.Add(new() { Width = LiveUi.Star });
        _body.Children.Add(_groups);
        _body.Children.Add(_listArea);

        var root = new Grid { Padding = new(0, 12, 0, 8) };
        foreach (var height in new[] { LiveUi.Auto, LiveUi.Auto, LiveUi.Star }) root.RowDefinitions.Add(new() { Height = height });
        root.Children.Add(_header);
        root.Children.Add(_searchRow.At(1));
        root.Children.Add(_body.At(2));
        Content = root;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        PreviewKeyDown += OnKey;
        AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => _byKeys = false), true);

        _model.Changed += Draw;
        _model.Picked += setup.Pick;
        _model.GuideAsked += setup.ShowInGuide;
        _clock.Tick += (_, _) => Tick();
        setup.Reads.WindowShownChanged += OnMoment;
        setup.Reads.Clock.Changed += OnMoment;
        LiveChannelFindings.Changed += OnFound;
        _language = AppLocalization.Register(this, Say);
        CharacterReceived += OnCharacter;
        Loaded += (_, _) =>
        {
            Size(this);
            // The keys are the list's from the first moment: a number typed on while it is read is not lost on the cross.
            if (!_rows.HasFocus && !SearchHasFocus) _rows.Hold();
        };
        Say();
    }

    internal ChannelListModel Model => _model;
    internal ChannelListRows Rows => _rows;

    private void Post(Action action) => DispatcherQueue.TryEnqueue(() => action());

    /// <summary>Sizes text drawn after the app's text was sized the way the viewer has it.</summary>
    internal static void Size(DependencyObject drawn) => App.Services.GetService<AccessibilityService>()?.ApplySavedToNew(drawn);

    /// <summary>Begins to read. The panel need not be in a window yet.</summary>
    internal void Start()
    {
        if (_started) return;
        _started = true;
        _clock.Start();
        _model.Start();
    }

    /// <summary>A digit typed while the panel is open, wherever the focus is.</summary>
    internal void Type(string digit)
    {
        _byKeys = true;
        _model.TypeInRows(digit);
    }

    // ---- size ------------------------------------------------------------------------------------------------------

    /// <summary>The player's window has this size: what stands where follows it, as in the browser.</summary>
    internal void Fit(double windowWidth, double windowHeight)
    {
        if (windowWidth == _windowWidth && windowHeight == _windowHeight) return;
        (_windowWidth, _windowHeight) = (windowWidth, windowHeight);
        var wide = windowWidth >= ChannelListPlacement.WideFrom;
        var roomy = windowWidth >= 640;
        var width = ChannelListPlacement.For(windowWidth, windowHeight).Width;
        var side = roomy ? 20 : 16;
        _header.Margin = _searchRow.Margin = new(side, 0, side, 12);
        // Sized with the rest of the text as the panel comes into its window; by hand after that.
        _search.FontSize = (wide ? 14 : 16) * (IsLoaded ? _textScale : 1);
        _picker.Margin = roomy ? new(16, 0, 16, 0) : new(12, 0, 12, 0);
        _rows.Margin = roomy ? new(12, 0, 0, 0) : new(8, 0, 0, 0);
        _rows.EndRoom = roomy ? 14 : 12;

        // One scrolling row of chips in a low window; a taller one has room for two.
        var low = windowHeight < 544;
        _groupScroll.HorizontalScrollMode = !wide && low ? ScrollMode.Enabled : ScrollMode.Disabled;
        _groupScroll.HorizontalScrollBarVisibility = !wide && low ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Disabled;
        // Two lines and the space after them, none of a third.
        _groupScroll.MaxHeight = wide ? double.PositiveInfinity : 2 * (ChipLine * _textScale + 12) + 8;
        _groups.Padding = wide ? new(8, 0, 8, 8) : roomy ? new(16, 0, 16, 8) : new(12, 0, 12, 8);
        _groups.Width = wide ? 208 : double.NaN;
        _groups.BorderThickness = new(0, 0, wide ? 1 : 0, 0);
        _more.MaxWidth = wide ? double.PositiveInfinity : .43 * width;

        var compact = width < 384;
        if (_look.Compact != compact)
        {
            _look.Compact = compact;
            _rows.Refresh();
        }
        if (_groupScroll.Content == null || wide != _wide)
        {
            _model.Wide = _wide = wide;
            Grid.SetRowSpan(_groups, wide ? 2 : 1);
            Grid.SetColumnSpan(_groups, wide ? 1 : 2);
            _listArea.At(wide ? 0 : 1, wide ? 1 : 0);
            Grid.SetRowSpan(_listArea, wide ? 2 : 1);
            Grid.SetColumnSpan(_listArea, wide ? 1 : 2);
            _chipRow.Children.Clear();
            _chipColumn.Children.Clear();
            if (_groups.Child is HudLine before) before.Children.Clear();
            _groups.Child = null;
            _groupScroll.Content = wide ? _chipColumn : _chipRow;
            // Beside the chips the way to the other groups is always in view; in the column it is the last entry.
            _groups.Child = wide ? _groupScroll : new HudLine(_groupScroll, 6) { AtTop = true, Fills = true, Children = { _groupScroll, _more } };
            foreach (var chip in _chips.Values) chip.Stand(wide);
            _more.Stand(wide);
            DrawGroups();
        }
    }

    // ---- drawing ---------------------------------------------------------------------------------------------------

    private void Say()
    {
        if (_disposed) return;
        AppLocalization.ApplyDirection(this);
        _title.Text = LiveStrings.Get("web.tv.player.channels", "Channels");
        AutomationProperties.SetName(this, _title.Text);
        AutomationProperties.SetName(_rows, _title.Text);
        _close.Named(LiveStrings.Get("web.ui.close", "Close"), tip: true);
        HudSearchField.Say(_search, LiveStrings.Get("web.tv.player.find.placeholder", "Channel number or show"), LiveStrings.Get("web.tv.player.find.label", "Find a channel"));
        AutomationProperties.SetName(_groups, LiveStrings.Get("web.tv.guide.filterLabel", "Channels shown"));
        AutomationProperties.SetName(_picker, LiveStrings.Get("web.tv.groups.browse", "Browse by group"));
        _picker.Say();
        _checking.Text = LiveStrings.Get("web.tv.search.checkingPrograms", "Checking program titles\u2026");
        _previousFailed.Say(LiveStrings.Get("web.tv.player.previousChannelsFailed", "Couldn\u2019t load the previous channels."));
        _nextFailed.Say(LiveStrings.Get("web.tv.player.nextChannelsFailed", "Couldn\u2019t load the next channels."));
        _clearSearch.Content = LiveStrings.Get("web.tv.search.clear", "Clear search");
        _retry.Content = LiveStrings.Get("common.tryAgain", "Try again");
        _look.Times = _setup.Times();
        _look.Version++;
        _rows.Refresh();
        _model.Refresh();
    }

    /// <summary>What stands around the rows.</summary>
    private void Draw()
    {
        if (_disposed) return;
        _number.Set(_model.TypedNumber);
        _numberChip.Show(_model.TypedNumber.Length > 0);
        // The text the model has of its own: a letter typed on the rows, or none after a number.
        if (_search.Text != _model.Search)
        {
            _search.Text = _model.Search;
            _search.SelectionStart = _search.Text.Length;
        }
        DrawGroups();

        var picker = _model.Picker;
        if (picker != null)
        {
            var opens = _picker.Visibility != Visibility.Visible;
            _picker.Show(true);
            _picker.Show(picker);
            if (opens) FocusWhenLoaded(_picker.Box, FocusState.Programmatic);
        }
        else _picker.Show(false);
        // The picker stands in the list's place: the rows keep their place, unseen and out of reach.
        var shown = picker == null && _model.Rows.Count > 0;
        // Keep keyboard focus on the list while a number replaces the old rows.
        (_rows.Opacity, _rows.IsHitTestVisible, _rows.IsEnabled) = (shown ? 1 : 0, shown && _model.RowsCurrent, picker == null);
        AutomationProperties.SetAccessibilityView(_rows, shown ? AccessibilityView.Content : AccessibilityView.Raw);
        _rows.SetActive(_model.ActiveIndex);

        _checking.Show(_model.ChecksPrograms);
        _previousFailed.Show(_model.PreviousFailed, !_model.IsFetching);
        _nextFailed.Show(_model.NextFailed, !_model.IsFetching);
        var empty = _model.Empty;
        _empty.Show(empty != null);
        if (empty == null) return;
        _emptyText.Set(empty.Text);
        _clearSearch.Show(empty.CanClearSearch);
        _retry.Show(empty.CanRetry);
    }

    private void DrawGroups()
    {
        if (_groupScroll.Content is not Panel place) return;
        // The rest comes in one step, once all of it is known. In the row, where a count that comes pushes its neighbors along, so do the first two.
        var settled = _model.GroupsSettled;
        var entries = settled ? _model.Groups : [.. _model.Groups.Take(2)];
        (_groupScroll.Opacity, _groupScroll.IsHitTestVisible, _groupScroll.IsEnabled) = settled || _wide ? (1, true, true) : (0, false, false);
        for (var at = 0; at < entries.Count; at++)
        {
            var entry = entries[at];
            if (!_chips.TryGetValue(entry.Key, out var chip))
            {
                _chips[entry.Key] = chip = new GroupChip(entry.Key, entry.Kind == ChannelGroupKind.Favorites ? "star" : null);
                chip.Stand(_wide);
                var made = chip;
                chip.Click += (_, _) =>
                {
                    _model.ChooseGroup(made.Key);
                    made.Focus(FocusState.Pointer);
                };
            }
            chip.Show(entry.Name, entry.Count, pressed: _model.PressedGroup == entry.Key, stop: _model.Group.Key == entry.Key);
            Put(place, chip, at);
        }
        foreach (var gone in _chips.Keys.Where(key => !entries.Any(entry => entry.Key == key)).ToArray())
        {
            place.Children.Remove(_chips[gone]);
            _chips.Remove(gone);
        }
        // The column holds the way to the other groups as its last entry.
        if (_wide) Put(place, _more, entries.Count);
        _more.Show(settled && _model.SourceGroupCount > 0);
        if (_model.SourceGroupCount > 0) _more.Show(LiveStrings.Get("web.tv.groups.title", "Groups"), _model.SourceGroupCount, pressed: false, stop: true);

        // Moves nothing that is where it belongs: a chip taken out for a moment would lose the focus.
        static void Put(Panel place, UIElement chip, int at)
        {
            if (at < place.Children.Count && ReferenceEquals(place.Children[at], chip)) return;
            place.Children.Remove(chip);
            place.Children.Insert(Math.Min(at, place.Children.Count), chip);
        }
    }

    private void Tick()
    {
        if (_disposed || !_setup.Reads.WindowShown) return;
        _look.Now = _setup.Reads.Clock.Now;
        _look.Times = _setup.Times();
        _rows.Tick();
    }

    // Raised on any thread.
    private void OnMoment() => Post(Tick);
    private void OnFound(string channelId) => Post(Tick);

    // ---- what the model asks of the panel --------------------------------------------------------------------------

    public bool RowsHaveFocus => _rows.HasFocus;
    public bool SearchHasFocus => _search.FocusState != FocusState.Unfocused;

    public void ShowRows(IReadOnlyList<TvOnNowItem> rows, double top)
    {
        // Set in a size of its own, wider than its digits: a number with a letter or two still fits.
        _look.NumberWidth = Math.Ceiling(_model.NumberChars * 11 * _textScale);
        (_look.Offset, _look.Total, _look.Now) = (_model.Offset, _model.Total, _setup.Reads.Clock.Now);
        _rows.Show(rows, top);
    }

    public void ScrollTo(double top) => _rows.ScrollTo(top);
    public void HoldFocus() => _rows.Hold();

    public void FocusRow(int index)
    {
        // The picker has just gone: rows still out of reach can take no focus.
        if (_model.Picker == null) _rows.IsEnabled = true;
        _rows.FocusRow(index, By);
    }

    public void FocusSearch()
    {
        _search.Focus(By);
        _search.SelectionStart = _search.Text.Length;
    }

    public void FocusGroup(string key)
    {
        var chip = key == ChannelListModel.PickerKey ? _more : _chips.GetValueOrDefault(key);
        if (chip == null) return;
        chip.TabStop = true;
        FocusWhenLoaded(chip, By);
    }

    // The ring is shown to a viewer who uses the keys, as in a browser.
    private FocusState By => _byKeys ? FocusState.Keyboard : FocusState.Programmatic;

    private static void FocusWhenLoaded(Control control, FocusState by)
    {
        if (control.IsLoaded && control.Focus(by)) return;
        // It has just come, and can take the focus once it has been laid out.
        void Settled(object? sender, object args)
        {
            if (!control.IsLoaded) return;
            control.LayoutUpdated -= Settled;
            control.Focus(by);
        }
        control.LayoutUpdated += Settled;
    }

    // ---- keys ------------------------------------------------------------------------------------------------------

    internal static bool HasModifier => IsDown(VirtualKey.Control) || IsDown(VirtualKey.Menu) || IsDown(VirtualKey.LeftWindows) || IsDown(VirtualKey.RightWindows);

    private static bool IsDown(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    internal static ChannelListKey? KeyOf(VirtualKey key) => key switch
    {
        VirtualKey.Up or VirtualKey.GamepadDPadUp or VirtualKey.GamepadLeftThumbstickUp => ChannelListKey.Up,
        VirtualKey.Down or VirtualKey.GamepadDPadDown or VirtualKey.GamepadLeftThumbstickDown => ChannelListKey.Down,
        VirtualKey.Left or VirtualKey.GamepadDPadLeft or VirtualKey.GamepadLeftThumbstickLeft => ChannelListKey.Left,
        VirtualKey.Right or VirtualKey.GamepadDPadRight or VirtualKey.GamepadLeftThumbstickRight => ChannelListKey.Right,
        VirtualKey.PageUp => ChannelListKey.PageUp,
        VirtualKey.PageDown => ChannelListKey.PageDown,
        VirtualKey.Home => ChannelListKey.Home,
        VirtualKey.End => ChannelListKey.End,
        _ => null,
    };

    private bool RightToLeft => FlowDirection == FlowDirection.RightToLeft;

    private void OnKey(object sender, KeyRoutedEventArgs args)
    {
        _byKeys = true;
        // The key that opened the list can still be held: it picks nothing in it.
        if (args.Key is VirtualKey.Enter or VirtualKey.Space && args.KeyStatus.WasKeyDown)
        {
            args.Handled = args.OriginalSource is not TextBox;
            return;
        }
        if (args.Key is not (VirtualKey.Escape or VirtualKey.GamepadB or VirtualKey.GoBack) || HasModifier) return;
        args.Handled = true;
        if (!_model.Escape()) _setup.Close();
    }

    private void OnRowKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || HasModifier) return;
        args.Handled = args.Key == VirtualKey.Back ? _model.Backspace() : KeyOf(args.Key) is { } key && _model.PressInRows(key, RightToLeft);
    }

    private void OnRowCharacter(UIElement sender, CharacterReceivedRoutedEventArgs args)
    {
        if (args.Handled || HasModifier) return;
        args.Handled = _model.TypeInRows(args.Character.ToString());
    }

    // A digit is the list's wherever the focus is, but for a box to type in.
    private void OnCharacter(UIElement sender, CharacterReceivedRoutedEventArgs args)
    {
        if (args.Handled || HasModifier || !char.IsAsciiDigit(args.Character) || args.OriginalSource is TextBox) return;
        args.Handled = _model.TypeInRows(args.Character.ToString());
    }

    private void OnSearchKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || HasModifier) return;
        // Enter that confirms a candidate of an input method comes as another key.
        args.Handled = args.Key switch
        {
            VirtualKey.Enter => _model.EnterInSearch(),
            VirtualKey.Down or VirtualKey.GamepadDPadDown => _model.DownInSearch(),
            _ => false,
        };
    }

    private void OnGroupKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || HasModifier || KeyOf(args.Key) is not { } key) return;
        var at = args.OriginalSource as DependencyObject;
        while (at != null && at is not GroupChip) at = VisualTreeHelper.GetParent(at);
        args.Handled = _model.PressInGroups((at as GroupChip)?.Key, key, RightToLeft);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _clock.Stop();
        _language.Dispose();
        _setup.Reads.WindowShownChanged -= OnMoment;
        _setup.Reads.Clock.Changed -= OnMoment;
        LiveChannelFindings.Changed -= OnFound;
        _model.Changed -= Draw;
        _model.Dispose();
        _rows.Rest();
    }

    /// <summary>One of the groups: a round chip in the row above the list, a line of the column beside it.</summary>
    private sealed class GroupChip : HudButton
    {
        private readonly TextBlock _name = HudColors.Text(13, FontWeights.SemiBold, ChipLine).Foreign(), _count = HudColors.Text(12, FontWeights.Medium, 16).Tabular();
        private readonly Canvas? _icon;
        private bool _wide, _pressed;

        internal GroupChip(string key, string? icon)
        {
            Key = key;
            _icon = icon == null ? null : LiveIcon.Create(icon, 14, HudColors.Ash);
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            VerticalContentAlignment = VerticalAlignment.Center;
            var words = new HudLine(_name, 6);
            if (_icon != null) words.Children.Add(_icon);
            words.Children.Add(_name);
            Content = new HudLine(words, 6, _count) { Children = { words, _count } };
            Painted += Recolor;
            Loaded += (_, _) => Size(this);
        }

        internal string Key { get; }

        /// <param name="wide">In the column, or in the row.</param>
        internal void Stand(bool wide)
        {
            _wide = wide;
            // The ring takes two pixels of the room at each side.
            Padding = wide ? new(10, 6, 10, 6) : new(8, 4, 8, 4);
            CornerRadius = new(wide ? 12 : 16);
            // A name can be 200 characters: in the row it is cut short.
            MaxWidth = wide ? double.PositiveInfinity : 176;
            HorizontalAlignment = wide ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
            Recolor();
            Repaint();
        }

        internal void Show(string name, int? count, bool pressed, bool stop)
        {
            _name.Set(name);
            _count.Set(count is { } channels ? LiveStrings.Count(channels) : "");
            this.Named(name + (count is { } spoken ? ", " + (Key == ChannelListModel.PickerKey ? LiveStrings.Count(spoken) : LiveStrings.Channels(spoken)) : ""));
            if (ToolTipService.GetToolTip(this) as string != name) ToolTipService.SetToolTip(this, name);
            AutomationProperties.SetItemStatus(this, pressed ? Core.Localization.AppStrings.Get("web.player.quality.selected", fallback: "Selected") : "");
            TabStop = stop;
            if (_pressed == pressed) return;
            _pressed = pressed;
            Repaint();
        }

        private void Repaint()
        {
            if (_pressed) Colors(HudColors.Paper, HudColors.Paper, HudColors.Ink);
            else Colors(_wide ? LiveUi.Clear : HudColors.Hover, HudColors.Hover, HudColors.Paper);
        }

        private void Recolor()
        {
            var text = _pressed ? HudColors.Ink : IsPointerOver ? HudColors.Paper : HudColors.Ash;
            _name.Foreground = _count.Foreground = text;
            if (_icon != null) LiveIcon.Paint(_icon, text, filled: false);
        }
    }

    /// <summary>A page before or after the rows that could not be read, said where it would be.</summary>
    private sealed class PageFailure : Grid
    {
        private readonly TextBlock _text = HudColors.Text(14, lineHeight: 20, lines: 2);
        private readonly HudButton _again;

        internal PageFailure(Action again)
        {
            _again = HudButton.Small("", again);
            _text.Padding = new(0, 7, 0, 7);
            Children.Add(new CenteredWrapPanel { HorizontalSpacing = 8, VerticalSpacing = 4, Children = { _text, _again } });
            Padding = new(12, 4, 12, 4);
            AutomationProperties.SetLiveSetting(_text, AutomationLiveSetting.Assertive);
            Visibility = Visibility.Collapsed;
        }

        internal void Say(string text)
        {
            _text.Text = text;
            _again.Content = LiveStrings.Get("common.tryAgain", "Try again");
        }

        internal void Show(bool shown, bool canTry)
        {
            this.Show(shown);
            _again.Opacity = canTry ? 1 : .5;
            _again.IsHitTestVisible = canTry;
        }
    }
}
