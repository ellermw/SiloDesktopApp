using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using Windows.System;

namespace SiloPlayer.Controls.Live;

// The page's controls: the header, the filters, and the dialogs they open.
internal sealed partial class LiveBrowserView
{
    // The views there are to switch between, the one the page opens in first (official #7108).
    private static readonly LiveView[] Views = [LiveView.Guide, LiveView.OnNow];

    private readonly PageHeaderPanel _header = new();
    private readonly LiveFilterRow _filters = new();
    private readonly TextBlock _title = LiveUi.Text(30, FontWeights.Bold);
    private readonly Grid _heading = LiveUi.Columns(12, LiveUi.Auto, LiveUi.Star);
    private readonly StackPanel _facts = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly TextBlock _moment = LiveUi.Text(14, brush: "SecondaryTextBrush").Tabular();
    private readonly Run _momentNow = new() { FontWeight = FontWeights.Medium, Foreground = LiveUi.Resource("PrimaryTextBrush") }, _momentCount = new();
    private readonly TextBlock _zoneText = LiveUi.Text(12, FontWeights.SemiBold);
    private readonly StackPanel _actions = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly StackPanel _viewSwitch = new() { Orientation = Orientation.Horizontal };
    private readonly Dictionary<LiveView, Chip> _views = [];
    private readonly Dictionary<OnNowLayout, Chip> _layouts = [];
    private Button _zone = null!, _clear = null!;
    private Border _searchField = null!, _layoutSwitch = null!, _viewSwitchEdge = null!;
    private TextBox _search = null!;
    private Chip _all = null!, _favorites = null!, _kind = null!, _pick = null!, _hide = null!, _manage = null!;
    private StackPanel _picked = null!;
    private Button _pickedName = null!, _pickedRemove = null!;
    private TextBlock _pickedText = null!;
    private Chip _narrowed = null!;
    private double _width = 1200;
    private bool _low, _filtersShown;
    // The search as the box and the page last agreed on it.
    private string _searchSaid = "";
    private Action? _dialogClose;

    // The room of a count that is not known yet: a lineup of some hundred channels, on a profile's very first visit.
    private const string Uncounted = "000";

    /// <summary>A pill of the page's toolbars: an icon, a label and a count, filled with the accent while it is the one in use.</summary>
    internal sealed class Chip
    {
        private readonly Canvas? _icon;
        private readonly bool _fillsIcon;
        private readonly string _idleStyle, _idleInk;
        private readonly Brush? _idleGround;
        private bool? _on;

        internal Chip(string? icon, string idleStyle, double height, Action press, string idleInk = "SecondaryTextBrush", Brush? idleGround = null, bool fillsIcon = false, double textSize = 13)
        {
            (_idleStyle, _idleInk, _idleGround, _fillsIcon) = (idleStyle, idleInk, idleGround, fillsIcon);
            Label = LiveUi.Text(textSize, FontWeights.SemiBold);
            Count = LiveUi.Text(12, FontWeights.Medium).Tabular();
            Label.VerticalAlignment = Count.VerticalAlignment = VerticalAlignment.Center;
            // At 125% the space between them is rounded up, and what comes last would lose its end for a part of a pixel.
            Count.TextTrimming = TextTrimming.None;
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            if (icon != null)
            {
                _icon = LiveIcon.Create(icon);
                _icon.VerticalAlignment = VerticalAlignment.Center;
                content.Children.Add(_icon);
            }
            content.Children.Add(Label);
            content.Children.Add(Count);
            Count.Show(false);
            Button = LiveUi.Pill(idleStyle, height, new(12, 0, 12, 0), content);
            Button.Click += (_, _) => press();
            Set(false);
        }

        internal Button Button { get; }
        internal TextBlock Label { get; }
        internal TextBlock Count { get; }

        internal void Set(bool on)
        {
            if (_on == on) return;
            _on = on;
            Button.Style = LiveUi.StyleOf(on ? "AccentButtonStyle" : _idleStyle);
            // The style's own numbers are the app's buttons'; these are the page's pills.
            if (!on && _idleGround != null) Button.Background = _idleGround;
            else Button.ClearValue(Control.BackgroundProperty);
            var ink = LiveUi.Resource(on ? "AccentForegroundBrush" : _idleInk);
            Label.Foreground = Count.Foreground = ink;
            if (_icon != null) LiveIcon.Paint(_icon, ink, on && _fillsIcon);
            AutomationProperties.SetItemStatus(Button, on ? "Selected" : "");
        }

        /// <summary>The label, or its icon alone: then the label is its name and its tip. A count on its way has its room already.</summary>
        internal void Say(string label, bool labelled, string? count = null, bool counting = false)
        {
            Label.Set(label);
            Label.Show(labelled || _icon == null);
            Count.Set(count ?? (counting ? Uncounted : ""));
            Count.Opacity = count == null ? 0 : 1;
            Count.Show(Count.Text.Length > 0);
            Button.Named(string.IsNullOrEmpty(count) ? label : label + ", " + count);
            var tip = Label.Visibility == Visibility.Visible ? null : label;
            if (ToolTipService.GetToolTip(Button) as string != tip) ToolTipService.SetToolTip(Button, tip);
        }
    }

    // ---- the header -------------------------------------------------------------------------------------------

    private void BuildHeader()
    {
        AutomationProperties.SetHeadingLevel(_title, AutomationHeadingLevel.Level1);
        _title.VerticalAlignment = VerticalAlignment.Center;
        _moment.Inlines.Add(_momentNow);
        _moment.Inlines.Add(_momentCount);
        _moment.VerticalAlignment = VerticalAlignment.Center;
        // The zone in a few letters: its whole name would wrap the header.
        _zone = LiveUi.Pill("OutlineButtonStyle", 24, new(10, 0, 10, 0), _zoneText);
        _zone.Background = LiveUi.Resource("SurfaceBrush");
        _zone.VerticalAlignment = VerticalAlignment.Center;
        _zone.Click += (_, _) => OpenZones();
        _facts.Children.Add(_moment);
        _facts.Children.Add(_zone);
        _heading.RowDefinitions.Add(new() { Height = LiveUi.Auto });
        _heading.RowDefinitions.Add(new() { Height = LiveUi.Auto });
        _heading.Children.Add(_title);
        _heading.Children.Add(_facts);

        _clear = new Button
        {
            Style = LiveUi.StyleOf("GhostButtonStyle"), Width = 24, Height = 24, MinWidth = 0, MinHeight = 0, Padding = new(0), CornerRadius = new(12), Margin = new(0, 0, -4, 0),
            Content = LiveIcon.Create("x", 16, LiveUi.Resource("SecondaryTextBrush")), Visibility = Visibility.Collapsed,
        };
        (_searchField, _search) = LiveSearchField.Create("", 40, _clear);
        _search.TextChanged += (_, _) =>
        {
            _clear.Show(_search.Text.Length > 0);
            _searchSaid = TvListFilter.CapSearch(_search.Text);
            _model.SetSearch(_search.Text);
        };
        _search.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Escape || _search.Text.Length == 0) return;
            args.Handled = true;
            _search.Text = "";
        };
        _clear.Click += (_, _) =>
        {
            _search.Text = "";
            _search.Focus(FocusState.Programmatic);
        };
        foreach (var view in Views)
        {
            var chip = new Chip(view == LiveView.OnNow ? "layout-grid" : "rows-3", "GhostButtonStyle", 32, () => _model.PickView(view), textSize: 14);
            _views[view] = chip;
            _viewSwitch.Children.Add(chip.Button);
        }
        _viewSwitchEdge = new Border
        {
            Background = LiveUi.Resource("SurfaceBrush"), BorderBrush = LiveUi.Resource("BorderBrush"), BorderThickness = new(1), CornerRadius = new(21), Padding = new(4), Child = _viewSwitch,
        };
        // A low window gives the guide the filters' line; this opens them.
        _narrowed = new Chip("funnel", "SecondaryButtonStyle", 36, () =>
        {
            _filtersShown = !_filtersShown;
            _filters.Show(_filtersShown);
        });
        _narrowed.Label.MaxWidth = 200;
        _narrowed.Button.Show(false);
        _actions.Children.Add(_searchField);
        _actions.Children.Add(_viewSwitchEdge);
        _actions.Children.Add(_narrowed.Button);
        _header.Children.Add(_heading);
        _header.Children.Add(_actions);
    }

    /// <param name="low">The guide in a window too low for its controls: the title and the filters give way to rows.</param>
    private void FitHeader(double width, double viewport, bool low)
    {
        _width = width;
        if (_low != low)
        {
            _low = low;
            _filtersShown = false;
        }
        _title.Show(!low);
        _narrowed.Button.Show(low);
        _filters.Show(!low || _filtersShown);
        var wide = width >= 768;
        // Under the title from a tablet's width, beside it before.
        Grid.SetRow(_facts, wide ? 1 : 0);
        Grid.SetColumn(_facts, wide ? 0 : 1);
        Grid.SetColumnSpan(_facts, wide ? 2 : 1);
        _facts.Margin = new(0, wide ? 4 : 0, 0, 0);
        _moment.Show(width >= 576 && !low);
        var size = viewport >= 640 ? 30d : 24;
        if (App.Services.GetService<AccessibilityService>() is { } readability) readability.SetLayoutTextSize(_title, size, size * 1.2);
        else _title.FontSize = size;
        _actions.Orientation = width < 512 ? Orientation.Vertical : Orientation.Horizontal;
        _searchField.Width = width < 512 ? Math.Max(120, width) : width >= 1024 ? 320 : 240;
    }

    private void DrawHeader()
    {
        _title.Set(LiveStrings.Get("web.tv.title", "Live"));
        _momentCount.Text = LiveProgramText.Separator + LiveStrings.Channels(_model.ChannelCount ?? 100);
        // The zone's pill stands after the count, so the count has its room before it is known.
        _momentCount.Foreground = _model.ChannelCount == null ? LiveUi.Clear : LiveUi.Resource("SecondaryTextBrush");
        DrawClock();
        var (label, placeholder) = (LiveStrings.Get("web.tv.search.label", "Search channels and shows"), LiveStrings.Get("web.tv.search.placeholder", "Search channels or shows"));
        _search.Named(label);
        if (_search.PlaceholderText != placeholder) _search.PlaceholderText = placeholder;
        _clear.Named(LiveStrings.Get("web.tv.search.clear", "Clear search"));
        // What an address or a button said. The box tells of the viewer's own typing a moment after it: a drawing in between
        // does not put the text before it back.
        if (_searchSaid != _model.Browse.Search)
        {
            _searchSaid = _model.Browse.Search;
            if (_search.Text != _searchSaid) _search.Text = _searchSaid;
        }
        _viewSwitchEdge.Named(LiveStrings.Get("web.tv.view.label", "View"));
        foreach (var (view, chip) in _views)
        {
            chip.Say(view == LiveView.OnNow ? LiveStrings.Get("web.tv.view.onNow", "On Now") : LiveStrings.Get("web.tv.view.fullGuide", "Full Guide"), labelled: true);
            chip.Set(_model.View == view);
        }
        var browse = _model.Browse;
        var narrowed = string.Join(LiveProgramText.Separator, new[] { _model.PickName ?? (browse.Favorites ? LiveStrings.Get("web.tv.guide.favorites", "Favorites") : null), browse.Kind is { } kind ? LiveStrings.Kind(kind) : null }.OfType<string>());
        _narrowed.Say(narrowed.Length > 0 ? narrowed : LiveStrings.Get("web.tv.guide.all", "All"), true);
        _narrowed.Set(narrowed.Length > 0);
        _narrowed.Button.Named(LiveStrings.Get("web.tv.guide.filterLabel", "Channels shown"), tip: true);
    }

    private void DrawClock()
    {
        var now = _context.Now == default ? _reads.Clock.Now : _context.Now;
        var text = _context.Time.Day(now) + LiveProgramText.Separator + _context.Time.Time(now);
        if (_momentNow.Text != text) _momentNow.Text = text;
        AutomationProperties.SetName(_moment, text + (_model.ChannelCount == null ? "" : _momentCount.Text));
        _zoneText.Set(TvTimeZones.Abbreviation(_context.Time.ZoneId, now));
        var zone = TvTimeZones.Name(_context.Time.ZoneId, now);
        _zone.Named(LiveStrings.Get("web.tv.timeZone.button", $"Times in {zone}", ("zone", zone)), tip: true);
    }

    // ---- the filters ------------------------------------------------------------------------------------------

    private void BuildFilters()
    {
        var surface = LiveUi.Resource("SurfaceBrush");
        _all = new Chip(null, "SecondaryButtonStyle", 36, () => _model.ShowAll(), idleGround: surface);
        _favorites = new Chip("star", "SecondaryButtonStyle", 36, () => _model.PickFavorites(), idleGround: surface, fillsIcon: true);
        _filters.Children.Add(new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6, Children = { _all.Button, _favorites.Button } });

        _kind = new Chip("shapes", "SecondaryButtonStyle", 36, OpenKinds, idleGround: surface);
        _pick = new Chip("funnel", "SecondaryButtonStyle", 36, OpenPicker, idleGround: surface);
        // The name opens the picker again; the cross takes the pick off.
        _pickedText = LiveUi.Text(13, FontWeights.SemiBold, "AccentForegroundBrush").Foreign();
        _pickedText.MaxWidth = 190;
        _pickedName = LiveUi.Pill("AccentButtonStyle", 36, new(12, 0, 6, 0), LiveUi.IconLabel(LiveIcon.Create("funnel", 16, LiveUi.Resource("AccentForegroundBrush")), _pickedText));
        _pickedName.CornerRadius = new(18, 0, 0, 18);
        _pickedName.Click += (_, _) => OpenPicker();
        _pickedRemove = LiveUi.Pill("AccentButtonStyle", 36, new(4, 0, 10, 0), LiveIcon.Create("x", 14, LiveUi.Resource("AccentForegroundBrush")));
        _pickedRemove.CornerRadius = new(0, 18, 18, 0);
        _pickedRemove.Click += (_, _) =>
        {
            _model.RemovePick();
            LiveUi.FocusSoon(() => _pick.Button);
        };
        _picked = new StackPanel { Orientation = Orientation.Horizontal, Children = { _pickedName, _pickedRemove } };
        _hide = new Chip("eye-off", "GhostButtonStyle", 32, HideCollection, "PrimaryTextBrush", textSize: 14);
        _manage = new Chip("folder-cog", "GhostButtonStyle", 32, OpenCollections, "PrimaryTextBrush", textSize: 14);
        var switches = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (layout, icon) in new[] { (OnNowLayout.Cards, "layout-grid"), (OnNowLayout.Shelves, "gallery-horizontal-end"), (OnNowLayout.List, "list") })
        {
            var chip = new Chip(icon, "GhostButtonStyle", 34, () => _model.PickLayout(layout));
            chip.Button.Padding = new(10, 0, 10, 0);
            _layouts[layout] = chip;
            switches.Children.Add(chip.Button);
        }
        _layoutSwitch = new Border { Background = surface, BorderBrush = LiveUi.Resource("BorderBrush"), BorderThickness = new(1), CornerRadius = new(19), Padding = new(1), Child = switches };
        foreach (var control in new UIElement[] { _kind.Button, _pick.Button, _picked, _hide.Button, _manage.Button, _layoutSwitch }) _filters.Children.Add(control);
    }

    private void FitFilters(double width)
    {
        _pickedText.MaxWidth = width >= 640 ? 190 : 140;
        DrawFilters();
    }

    private void DrawFilters()
    {
        var (browse, wide, labelled) = (_model.Browse, _width >= 1024, _width >= 640);
        AutomationProperties.SetName(_filters, LiveStrings.Get("web.tv.guide.filterLabel", "Channels shown"));
        _all.Say(LiveStrings.Get("web.tv.guide.all", "All"), true, _model.ChannelCount is { } count ? LiveStrings.Count(count) : null, counting: true);
        _all.Set(browse.ShowsAll);
        _favorites.Say(LiveStrings.Get("web.tv.guide.favorites", "Favorites"), true, _model.FavoriteCount is { } favorites ? LiveStrings.Count(favorites) : null, counting: true);
        _favorites.Set(browse.Favorites);

        var type = LiveStrings.Get("web.tv.typeFilter.label", "Program type");
        _kind.Say(browse.Kind is { } kind ? LiveStrings.Kind(kind) : type, browse.Kind != null || labelled);
        if (browse.Kind != null) _kind.Button.Named(LiveStrings.Get("web.tv.typeFilter.named", $"Program type: {LiveStrings.Kind(browse.Kind)}", ("type", LiveStrings.Kind(browse.Kind))));
        _kind.Set(browse.Kind != null);

        var picked = _model.PickName;
        _picked.Show(picked != null);
        _pick.Button.Show(picked == null && _model.HasPicks);
        // An administrator can leave the sources' groups out: only collections are picked from then.
        _pick.Say(!_model.HasGroups ? LiveStrings.Get("web.tv.picker.collections", "Collections") : LiveStrings.Get("web.tv.picker.title", "Collections and groups"), labelled);
        if (picked != null)
        {
            _pickedText.Set(picked);
            _pickedName.Named(picked, tip: true);
            _pickedRemove.Named(LiveStrings.Get("web.tv.groups.remove", $"Stop showing only {picked}", ("group", picked)), tip: true);
        }
        _hide.Button.Show(_model.Browse.CollectionId != null);
        _hide.Button.IsEnabled = !_model.IsWritingCollection;
        _hide.Say(LiveStrings.Get("web.tv.guide.hideCollection", "Hide collection"), wide);
        _manage.Say(LiveStrings.Get("web.tv.collections.manage", "Manage collections"), wide);
        _layoutSwitch.Show(_model.View == LiveView.OnNow);
        AutomationProperties.SetName(_layoutSwitch, LiveStrings.Get("web.tv.onNow.layout.label", "Layout"));
        foreach (var (layout, chip) in _layouts)
        {
            chip.Say(layout switch
            {
                OnNowLayout.Cards => LiveStrings.Get("web.tv.onNow.layout.cards", "Cards"),
                OnNowLayout.Shelves => LiveStrings.Get("web.tv.onNow.layout.shelves", "Shelves"),
                _ => LiveStrings.Get("web.tv.onNow.layout.list", "List"),
            }, wide);
            chip.Set(_model.Layout == layout);
        }
    }

    // ---- the menu and the dialogs ------------------------------------------------------------------------------

    private void OpenKinds()
    {
        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        void Add(string text, string? kind)
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = "live-kind", IsChecked = _model.Browse.Kind == kind, MinWidth = 192 };
            if (ChannelColors.OfKind(kind) is { } color)
                item.Icon = Swatch(color.Accent);
            item.Click += (_, _) => _model.PickKind(kind);
            menu.Items.Add(item);
        }
        Add(LiveStrings.Get("web.tv.typeFilter.all", "All types"), null);
        menu.Items.Add(new MenuFlyoutSeparator());
        foreach (var kind in LiveProgramText.Kinds) Add(LiveStrings.Kind(kind), kind);
        menu.ShowAt(_kind.Button);
    }

    /// <summary>A color beside its name in a menu.</summary>
    internal static PathIcon Swatch(uint color) => new()
    {
        Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), "M6 3h4a3 3 0 0 1 3 3v4a3 3 0 0 1-3 3H6a3 3 0 0 1-3-3V6a3 3 0 0 1 3-3z"), Foreground = LiveUi.Solid(color),
    };

    /// <summary>One dialog at a time, closed with the page.</summary>
    private void Hold(LiveOverlay overlay)
    {
        _dialogClose = overlay.Close;
        overlay.Closed += () => _dialogClose = null;
    }

    private void OpenPicker()
    {
        if (_dialogClose != null || XamlRoot == null) return;
        // The chip that opened the dialog is gone once its pick is taken off: the control as it is now has the focus.
        Hold(LivePickerDialog.Create(XamlRoot, _model, () => _picked.Visibility == Visibility.Visible ? _pickedName : _pick.Button));
    }

    private void OpenCollections()
    {
        if (_dialogClose != null || XamlRoot == null) return;
        var dialog = new LiveCollectionsDialog(XamlRoot, _model, _reads, () => _manage.Button);
        _dialogClose = dialog.Close;
        dialog.Closed += () => _dialogClose = null;
    }

    private void OpenZones()
    {
        if (_dialogClose != null || XamlRoot == null) return;
        var dialog = new LiveTimeZoneDialog(XamlRoot, _model, _reads.Clock.Now, () => _zone);
        _dialogClose = dialog.Close;
        dialog.Closed += () => _dialogClose = null;
    }

    private async void HideCollection()
    {
        var toasts = App.Services.GetRequiredService<ToastService>();
        var model = _model;
        try
        {
            if (await model.HideActiveCollectionAsync() is not { } hidden || !model.IsCurrent()) return;
            // Long enough to read and reach. Collections is the way back after it.
            toasts.Success(LiveStrings.Get("web.tv.collections.hiddenToast", $"{hidden.Name} is hidden from your guide.", ("name", hidden.Name)) + "\n"
                + LiveStrings.Get("web.tv.collections.hiddenToastHint", "Collections can show it again later."), LiveStrings.Get("web.tv.collections.undo", "Undo"), async () =>
            {
                if (!model.IsCurrent()) return;
                try { await model.SetCollectionHiddenAsync(hidden.Id, false); }
                catch (OperationCanceledException) when (!model.IsCurrent()) { }
                catch (Exception)
                {
                    if (!model.IsCurrent()) return;
                    toasts.Error(LiveStrings.Get("web.tv.collections.undoFailed", $"Couldn\u2019t show {hidden.Name} again. Turn it back on in Collections.", ("name", hidden.Name)));
                }
            }, durationMs: 10_000);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { toasts.Error(LiveStrings.Failure(error, LiveStrings.Get("web.tv.collections.saveFailed", "Couldn\u2019t update the collection."))); }
    }
}
