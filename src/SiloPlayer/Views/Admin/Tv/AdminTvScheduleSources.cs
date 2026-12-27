using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Windows.System;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Section = SiloPlayer.Core.Services.Admin.AdminTvScheduleController;
using Text = SiloPlayer.Core.Services.Admin.AdminTvScheduleText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// The shows and library collections a channel plays (WebUI <c>ChannelSourcesField.tsx</c>, <c>SeasonPicker.tsx</c>): one search with a list under it, and
/// what was picked, each with a way out and a show with its seasons.
/// </summary>
internal sealed class AdminTvScheduleSources
{
    private const string NewSynced = "/admin/collections/new?type=synced";
    private const double Widest = 576;

    private readonly Section _section;
    private readonly AdminTvScheduleTouch _touch;
    private readonly AdminTvScheduleInput _search;
    private readonly TextBlock _problem = AdminTvScheduleUi.Problem("TvScheduleSourcesError");
    private readonly Grid _searchPart = new();
    // The list hangs under the search, over what follows: it takes no room, so nothing moves when it opens.
    private readonly Canvas _overlay = new();
    private readonly Border _list;
    private readonly StackPanel _hits = new();
    private readonly List<HitRow> _hitRows = [];
    private readonly TextBlock _status = Kit.Polite(Kit.Text("", 12, muted: true));
    private readonly StackPanel _failed;
    private readonly Grid _picked;
    private readonly StackPanel _pickedRows = new();
    private readonly Dictionary<(bool IsShow, string Id), PickedRow> _rows = [];
    private readonly StackPanel _match = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly AdminTvSelect _matches;
    private bool _open, _phone;

    internal StackPanel Root { get; } = new() { Spacing = 12 };

    internal AdminTvScheduleSources(Section section, AdminTvScheduleTouch touch)
    {
        (_section, _touch) = (section, touch);
        var label = Text.T("builder.sources.add");
        _search = new("TvScheduleSearch", label, Text.T("builder.sources.addPlaceholder"), 0, typed =>
        {
            _section.SetSearch(typed);
            Open(true);
        });
        touch.Add(_search.Box);
        _search.Box.AddHandler(UIElement.TappedEvent, new TappedEventHandler((_, _) => Open(true)), true);

        var link = Kit.Link(Kit.Text(Text.T("builder.sources.newSynced"), 12), "TvScheduleNewSynced",
            AdminShellPage.CanOpenHref(NewSynced) ? () => AdminShellPage.TryOpenHref(NewSynced) : null);
        Grid.SetColumn(link, 1);
        _status.MinHeight = 16;
        var foot = new Grid { ColumnSpacing = 16, Padding = new(14, 10, 14, 10), Children = { _status, link } };
        foot.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        foot.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _list = Kit.Named(new Border
        {
            Background = Ui.Brush("PopoverBrush"), BorderBrush = Kit.Line, BorderThickness = new(1), CornerRadius = new(Kit.RadiusXl), Visibility = Visibility.Collapsed,
            Child = new ScrollViewer
            {
                MaxHeight = 318, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new StackPanel { Children = { _hits, foot } },
            },
        }, "TvScheduleHits");
        Canvas.SetTop(_list, 6);
        _overlay.Children.Add(_list);
        _overlay.Height = 0;
        _searchPart.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _searchPart.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _searchPart.Children.Add(new StackPanel { Spacing = 6, Children = { AdminTvScheduleUi.Label(label), AdminTvScheduleUi.UpTo(Widest, _search.Box), _problem } });
        Grid.SetRow(_overlay, 1);
        _searchPart.Children.Add(_overlay);
        _searchPart.SizeChanged += (_, args) => _list.Width = Math.Min(Widest, args.NewSize.Width);
        // Over the rows that follow.
        Canvas.SetZIndex(_searchPart, 1);
        _searchPart.LostFocus += (_, _) => _searchPart.DispatcherQueue.TryEnqueue(CloseWhenLeft);
        _searchPart.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == VirtualKey.Down && !_open) Open(true);
            else if (args.Key == VirtualKey.Down && args.OriginalSource is TextBox) _hitRows.FirstOrDefault(row => row.CanTake)?.Button.Focus(FocusState.Keyboard);
            else if (args.Key == VirtualKey.Escape && _open)
            {
                if (args.OriginalSource is not TextBox) _search.Box.Focus(FocusState.Programmatic);
                Open(false);
            }
            else return;
            args.Handled = true;
        };

        var retry = touch.Add(Kit.Action(Text.T("common.retry"), "TvScheduleCollectionsRetry"));
        retry.Click += (_, _) => _ = _section.RetryCollectionsAsync();
        _failed = Kit.Polite(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { Kit.Text(Text.T("collections.loadFailed")), retry } });

        _picked = AdminTvScheduleUi.UpTo(Widest, Kit.Named(new Border { BorderBrush = Kit.Line, BorderThickness = new(1), CornerRadius = new(Kit.RadiusXl), Child = _pickedRows },
            "TvSchedulePicked", Text.T("builder.sources.picked")));

        var matchLabel = Text.T("builder.sources.matchLabel");
        _matches = new("TvScheduleMatch", matchLabel, double.NaN);
        AdminSettingsUi.UseInputEdge(touch.Add(_matches.Box));
        _matches.Chosen += value => _section.SetMatchesAll(value == "all");
        _match.Children.Add(Kit.Text(matchLabel, wrap: false));
        _match.Children.Add(_matches.Box);

        Root.Children.Add(_searchPart);
        Root.Children.Add(_failed);
        Root.Children.Add(_picked);
        Root.Children.Add(_match);
        // The "from a list" start opens on the lists there are.
        Open(section.ListsFirst);
    }

    internal bool Focus() => _search.Box.Focus(FocusState.Keyboard);
    internal void Close() { foreach (var row in _rows.Values) row.Close(); }

    internal void Fit(double window)
    {
        _phone = window < AdminTvScheduleUi.Small;
        foreach (var row in _rows.Values) row.Fit(_phone);
    }

    private void Open(bool open)
    {
        if (_open == open) return;
        _open = open;
        if (open) DrawHits();
        Kit.Show(_list, open);
    }

    private void CloseWhenLeft()
    {
        if (!_open || _searchPart.XamlRoot is not { } root) return;
        for (var at = FocusManager.GetFocusedElement(root) as DependencyObject; at != null; at = VisualTreeHelper.GetParent(at))
            if (ReferenceEquals(at, _searchPart)) return;
        Open(false);
    }

    internal void Draw()
    {
        _search.Show(_section.Typed);
        var refusal = _section.SourcesRefusal;
        AdminTvScheduleUi.Say(_problem, refusal);
        _search.Refuse(refusal);
        if (_open) DrawHits();
        Kit.Show(_failed, _section.CollectionsFailed);
        DrawPicked();
        Kit.Show(_match, _section.AsksMatch);
        if (_section.AsksMatch) _matches.Set([("any", Text.T("builder.sources.matchAny")), ("all", Text.T("builder.sources.matchAll"))], _section.Rule.MatchesAll ? "all" : "any");
    }

    // --- The list under the search ----------------------------------------------------------------------------------

    private void DrawHits()
    {
        var hits = _section.Hits;
        while (_hitRows.Count < hits.Count)
        {
            var row = new HitRow(_hitRows.Count, Pick);
            _hitRows.Add(row);
            _hits.Children.Add(row.Root);
        }
        for (var at = 0; at < _hitRows.Count; at++) _hitRows[at].Show(at < hits.Count ? hits[at] : null);
        AdminSettingsUi.UpdateLiveText(_status, _section.SearchStatus);
    }

    private void Pick(AdminTvSourceHit hit)
    {
        // The box stays the place to add the next one.
        _search.Box.Focus(FocusState.Programmatic);
        _section.Pick(hit);
    }

    private static readonly Lazy<ControlTemplate> RowShape = new(() => (ControlTemplate)XamlReader.Load(
        """
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button">
            <Grid x:Name="Root" Background="Transparent" Padding="{TemplateBinding Padding}">
                <VisualStateManager.VisualStateGroups><VisualStateGroup x:Name="CommonStates">
                    <VisualState x:Name="Normal"/>
                    <VisualState x:Name="PointerOver"><VisualState.Setters><Setter Target="Root.Background" Value="{StaticResource AccentBackgroundBrush}"/></VisualState.Setters></VisualState>
                    <VisualState x:Name="Pressed"><VisualState.Setters><Setter Target="Root.Background" Value="{StaticResource AccentBackgroundBrush}"/></VisualState.Setters></VisualState>
                    <VisualState x:Name="Disabled"><VisualState.Setters><Setter Target="Inside.Opacity" Value="0.6"/></VisualState.Setters></VisualState>
                </VisualStateGroup></VisualStateManager.VisualStateGroups>
                <ContentPresenter x:Name="Inside" Content="{TemplateBinding Content}" HorizontalAlignment="Stretch" VerticalAlignment="Center"/>
            </Grid>
        </ControlTemplate>
        """));

    private sealed class HitRow
    {
        private readonly TextBlock _name = Kit.Text("", wrap: false).Foreign(), _note = Kit.Text("", 12, muted: true, wrap: false).Foreign();
        private readonly Viewbox _add = Kit.Icon("plus", 16, Kit.Muted), _added = Kit.Icon("check", 16, Kit.Muted);
        private AdminTvSourceHit? _hit;

        internal Border Root { get; }
        internal Button Button { get; }
        internal bool CanTake => Root.Visibility == Visibility.Visible && Button.IsEnabled;

        internal HitRow(int place, Action<AdminTvSourceHit> pick)
        {
            _note.MaxWidth = 280;
            var row = new Grid { ColumnSpacing = 12 };
            foreach (var width in new[] { new GridLength(16), new GridLength(1, GridUnitType.Star), GridLength.Auto }) row.ColumnDefinitions.Add(new() { Width = width });
            row.Children.Add(_add);
            row.Children.Add(_added);
            Grid.SetColumn(_name, 1);
            row.Children.Add(_name);
            Grid.SetColumn(_note, 2);
            row.Children.Add(_note);
            Button = Kit.Named(new Button
            {
                Template = RowShape.Value, Content = row, MinHeight = 44, MinWidth = 0, Padding = new(14, 8, 14, 8), UseSystemFocusVisuals = true, FocusVisualMargin = new(3),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            }, "TvScheduleHit" + place);
            Button.Click += (_, _) => { if (_hit is { } hit) pick(hit); };
            Root = new() { Child = Button, BorderBrush = Kit.Line, BorderThickness = new(0, 0, 0, 1) };
        }

        internal void Show(AdminTvSourceHit? hit)
        {
            Kit.Show(Root, hit != null);
            if (hit == null || hit == _hit) return;
            _hit = hit;
            Kit.SetText(_name, hit.Name);
            Kit.SetText(_note, hit.Note);
            Kit.Show(_add, !hit.IsPicked);
            Kit.Show(_added, hit.IsPicked);
            Button.IsEnabled = hit.CanPick;
            AutomationProperties.SetName(Button, hit.Name + ", " + hit.Note);
        }
    }

    // --- What was picked --------------------------------------------------------------------------------------------

    private void DrawPicked()
    {
        var picked = _section.Picked;
        Kit.Show(_picked, picked.Count > 0);
        foreach (var gone in _rows.Keys.Except(picked.Select(source => (source.IsShow, source.Id))).ToArray()) _rows.Remove(gone);
        var views = new List<UIElement>(picked.Count);
        foreach (var source in picked)
        {
            if (!_rows.TryGetValue((source.IsShow, source.Id), out var row))
            {
                _rows[(source.IsShow, source.Id)] = row = new(_section, source, _touch);
                row.Fit(_phone);
            }
            row.Show(source, first: views.Count == 0);
            views.Add(row.Root);
        }
        AdminTvScheduleUi.Arrange(_pickedRows.Children, views);
    }

    private sealed class PickedRow
    {
        private const string All = "all", Rule = "rule", Loading = "loading", Retry = "retry";

        private readonly Section _section;
        private readonly TextBlock _name = Kit.Text("", wrap: false, medium: true).Foreign(), _note = Kit.Text("", 12, muted: true, wrap: false).Foreign();
        private readonly Grid _row = new() { ColumnSpacing = 12, RowSpacing = 4, MinHeight = 48, Padding = new(14, 6, 8, 6) };
        private readonly AdminTvScheduleMenu? _seasons;
        private readonly Button _remove;
        private AdminTvPickedSource _source;

        internal Border Root { get; }

        internal PickedRow(Section section, AdminTvPickedSource source, AdminTvScheduleTouch touch)
        {
            (_section, _source) = (section, source);
            foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }) _row.ColumnDefinitions.Add(new() { Width = width });
            _row.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
            _row.RowDefinitions.Add(new() { Height = GridLength.Auto });
            _row.Children.Add(Kit.Decorative(Kit.Icon(source.IsShow ? "tv" : "layers", 16, Kit.Muted)));
            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { _name, _note } };
            Grid.SetColumn(texts, 1);
            _row.Children.Add(texts);
            if (source.IsShow)
            {
                _seasons = new("TvScheduleSeasons_" + source.Id, 32, medium: false, double.NaN, FlyoutPlacementMode.BottomEdgeAlignedRight, Press);
                touch.Add(_seasons.Button);
                _seasons.Button.MaxWidth = 260;
                _seasons.Button.HorizontalAlignment = HorizontalAlignment.Left;
                _seasons.Opening += () =>
                {
                    ShowSeasons();
                    _ = _section.ReadSeasonsAsync(_source.Id);
                };
                _row.Children.Add(_seasons.Button);
            }
            _remove = Kit.IconAction("x", "", "TvScheduleRemove_" + source.Id);
            _remove.Click += (_, _) => _section.Remove(_source);
            Grid.SetColumn(_remove, 3);
            _row.Children.Add(_remove);
            Root = new() { Child = _row, BorderBrush = Kit.Line };
        }

        internal void Close() => _seasons?.Close();

        /// <summary>On a phone the seasons go under the name, which needs the line.</summary>
        internal void Fit(bool phone)
        {
            if (_seasons == null) return;
            Grid.SetRow(_seasons.Button, phone ? 1 : 0);
            Grid.SetColumn(_seasons.Button, phone ? 1 : 2);
            Grid.SetColumnSpan(_seasons.Button, phone ? 3 : 1);
        }

        internal void Show(AdminTvPickedSource source, bool first)
        {
            _source = source;
            Root.BorderThickness = new(0, first ? 0 : 1, 0, 0);
            Kit.SetText(_name, source.Name);
            Kit.SetText(_note, source.Note);
            var remove = Text.T("builder.sources.remove", ("name", source.Name));
            if (AutomationProperties.GetName(_remove) != remove) AutomationProperties.SetName(_remove, remove);
            if (_seasons == null) return;
            Kit.Show(_seasons.Button, source.Seasons != null);
            if (source.Seasons is { } seasons) _seasons.Show(seasons, Text.T("builder.sources.seasonsOf", ("name", source.Name)) + " " + seasons);
            if (_seasons.IsOpen) ShowSeasons();
        }

        private void ShowSeasons()
        {
            var menu = _section.SeasonsOf(_source.Id);
            var rows = new List<AdminTvScheduleMenuRow> { new(All, Text.T("builder.sources.allSeasonsNew"), menu.IsAll), new(Rule, "") };
            if (menu.IsLoading) rows.Add(new(Loading, Text.T("common.loading"), IsEnabled: false));
            else if (menu.HasFailed) rows.Add(new(Retry, Text.T("common.retry")));
            rows.AddRange(menu.Rows.Select(season => new AdminTvScheduleMenuRow(season.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), season.Name, season.IsChosen)));
            _seasons!.SetRows(rows);
        }

        private void Press(string key, bool ticked)
        {
            switch (key)
            {
                case All: _section.SetAllSeasons(_source.Id); break;
                case Retry: _ = _section.ReadSeasonsAsync(_source.Id); break;
                default: _section.SetSeason(_source.Id, int.Parse(key, System.Globalization.CultureInfo.InvariantCulture), ticked); break;
            }
            ShowSeasons();
        }
    }
}
