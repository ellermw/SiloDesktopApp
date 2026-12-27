using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.HomeOnNow;
using U = SiloPlayer.Controls.AdminSettingsUi;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// The channels an On Now row shows, as the administrator picks them for every profile (official <c>OnNowSourcePicker</c>): favorites, any
/// TV collection, or one group of any source, fifty at a time with search. The line under the list keeps its place, so nothing moves when
/// a list arrives.
/// </summary>
internal sealed class AdminHomeOnNowSourcePicker : StackPanel
{
    private readonly AdminHomeOnNowLists _lists;
    private readonly Action<HomeOnNowSource> _changed;
    private readonly List<(string Kind, Border Card, RadioButton Choice)> _cards = [];
    private readonly StackPanel _pick = new() { Spacing = 6 };
    private readonly TextBlock _label = U.Text("", 14);
    private readonly Grid _search = new() { Visibility = Visibility.Collapsed };
    private readonly StackPanel _pager = new() { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new(8, 0, 0, 0) };
    private readonly TextBox _typed;
    private readonly TextBlock _page = U.Text("", 14, true);
    private readonly Button _previous, _next;
    private readonly ComboBox _choices = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _state = U.Text("", 14, true);
    private readonly Button _retry;
    private IReadOnlyList<(string Value, string Label)> _shown = [];
    private bool _filling;

    private static string T(string key, object? values = null) => AdminHomeSectionsText.T(key, values);

    internal AdminHomeOnNowSourcePicker(AdminHomeOnNowLists lists, HomeOnNowSource source, bool? liveAvailable, Action<HomeOnNowSource> changed)
    {
        _lists = lists;
        _changed = changed;
        Source = source;
        Spacing = 8;
        AutomationProperties.SetAutomationId(this, "HomeSectionOnNowSource");
        var heading = U.Text(T("web.home.rows.onNow.source"), 14);
        heading.FontWeight = Microsoft.UI.Text.FontWeights.Medium;
        Children.Add(heading);
        if (liveAvailable == false)
        {
            var off = U.Text(T("web.home.rows.onNow.tvOff"), 14, true);
            AutomationProperties.SetAutomationId(off, "HomeSectionOnNowTvOff");
            Children.Add(off);
        }

        // The foreground ring and 8px dot of the WebUI's radio, as Settings draws its own.
        foreach (var state in new[] { "", "PointerOver", "Pressed" })
        {
            Resources["RadioButtonOuterEllipseCheckedStroke" + state] = U.Brush("PrimaryTextBrush");
            Resources["RadioButtonOuterEllipseCheckedFill" + state] = U.Brush("AppBackgroundBrush");
            Resources["RadioButtonCheckGlyphFill" + state] = U.Brush("PrimaryTextBrush");
            Resources["RadioButtonCheckGlyphStroke" + state] = U.Brush("PrimaryTextBrush");
        }
        Resources["RadioButtonCheckGlyphSize"] = 8d;
        var group = "on-now-" + Guid.NewGuid().ToString("N");
        foreach (var kind in new[] { HomeOnNowSource.Favorites, HomeOnNowSource.Collection, HomeOnNowSource.GroupKind })
            Children.Add(Card(kind, group));

        _label.FontWeight = Microsoft.UI.Text.FontWeights.Medium;
        _typed = U.Input(T("web.ui.select.searchOptions"), "HomeSectionOnNowSearch");
        _typed.PlaceholderText = T("web.ui.select.searchPlaceholder");
        _typed.MaxLength = 200;
        _typed.Width = double.NaN;
        _typed.HorizontalAlignment = HorizontalAlignment.Stretch;
        _typed.TextChanged += (_, _) => { if (_lists.Groups is { } groups && _typed.Text != groups.Typed) _ = groups.SearchAsync(_typed.Text); };
        _previous = Pager("chevron-left", "web.ui.pagination.previous", "HomeSectionOnNowPrevious");
        _next = Pager("chevron-right", "web.ui.pagination.next", "HomeSectionOnNowNext");
        _previous.Click += (_, _) => _ = _lists.Groups?.PreviousAsync();
        _next.Click += (_, _) => _ = _lists.Groups?.NextAsync();
        _search.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        _search.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _page.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetLiveSetting(_page, AutomationLiveSetting.Polite);
        _pager.Children.Add(_page); _pager.Children.Add(_previous); _pager.Children.Add(_next);
        Grid.SetColumn(_pager, 1);
        _search.Children.Add(_typed); _search.Children.Add(_pager);

        AutomationProperties.SetAutomationId(_choices, "HomeSectionOnNowChoice");
        _choices.SelectionChanged += (_, _) =>
        {
            if (_filling || _choices.SelectedItem is not ComboBoxItem { Tag: string value }) return;
            var next = HomeOnNowSource.From(Source.Kind, value, value);
            if (next == Source) return;
            Source = next;
            _changed(Source);
        };

        _retry = U.Action(T("common.retry"), "HomeSectionOnNowRetry");
        _retry.Click += (_, _) => _ = Source.Kind == HomeOnNowSource.Collection ? _lists.LoadCollectionsAsync() : _lists.LoadGroupsAsync();
        // The small size of the WebUI's button, so a failure never makes the line taller.
        _retry.Height = _retry.MinHeight = 24; _retry.FontSize = 12; _retry.Padding = new(8, 0, 8, 0); _retry.CornerRadius = new(8);
        var line = new Grid { ColumnSpacing = 8, MinHeight = 24 };
        line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _state.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAutomationId(_state, "HomeSectionOnNowState");
        AutomationProperties.SetLiveSetting(_state, AutomationLiveSetting.Polite);
        Grid.SetColumn(_retry, 1);
        line.Children.Add(_state); line.Children.Add(_retry);

        _pick.Children.Add(_label);
        _pick.Children.Add(_search);
        _pick.Children.Add(_choices);
        _pick.Children.Add(line);
        Children.Add(_pick);
        _lists.Changed += Show;
        Check();
        Show();
    }

    internal HomeOnNowSource Source { get; private set; }

    /// <summary>The form was rebuilt or closed: this picker no longer follows the lists.</summary>
    internal void Detach() => _lists.Changed -= Show;

    private static Button Pager(string icon, string nameKey, string id)
    {
        var button = AdminHomeSectionsUi.GhostIcon(icon, T(nameKey), id, 32, 8);
        button.BorderThickness = new(1);
        return button;
    }

    /// <summary>One radio card (official <c>RadioCardItem</c>): the whole card picks its kind.</summary>
    private Border Card(string kind, string group)
    {
        var label = T("web.home.rows.onNow." + (kind == HomeOnNowSource.Favorites ? "favorites" : kind == HomeOnNowSource.Collection ? "collection" : "group"));
        var choice = new RadioButton
        {
            Content = new TextBlock
            {
                Text = label, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
                Foreground = U.Brush("PrimaryTextBrush"),
            },
            GroupName = group, IsChecked = Source.Kind == kind, MinWidth = 0, Padding = new(10, 0, 14, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(choice, label);
        AutomationProperties.SetAutomationId(choice, "HomeSectionOnNow_" + kind);
        // The ring and the words centre in the radio's own 32px; the card pads it to the WebUI's height.
        var card = new Border { Child = choice, CornerRadius = new(12), BorderThickness = new(1), Padding = new(14, 7, 0, 7) };
        card.Tapped += (_, _) => choice.IsChecked = true;
        card.PointerEntered += (_, _) => { if (choice.IsChecked != true) card.Background = Accent(.6); };
        card.PointerExited += (_, _) => Check();
        choice.Checked += (_, _) => Select(kind);
        _cards.Add((kind, card, choice));
        return card;
    }

    private static Microsoft.UI.Xaml.Media.Brush Accent(double opacity) =>
        U.Brush("AccentBackgroundBrush") is Microsoft.UI.Xaml.Media.SolidColorBrush solid
            ? new Microsoft.UI.Xaml.Media.SolidColorBrush(solid.Color) { Opacity = opacity }
            : U.Brush("AccentBackgroundBrush");

    private void Check()
    {
        foreach (var (_, card, choice) in _cards)
        {
            var on = choice.IsChecked == true;
            card.Background = on ? Accent(1) : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
            card.BorderBrush = on ? AdminMonitorUi.Solid(AdminMonitorUi.Foreground, .7) : U.Brush("BorderBrush");
        }
    }

    private void Select(string kind)
    {
        Check();
        if (kind == Source.Kind) return;
        Source = HomeOnNowSource.From(kind, null, null);
        _shown = [];
        Show();
        // A list that failed earlier is read again when its source is picked again.
        if (kind == HomeOnNowSource.Collection) _ = _lists.LoadCollectionsAsync();
        else if (kind == HomeOnNowSource.GroupKind) _ = _lists.LoadGroupsAsync();
        _changed(Source);
    }

    private void Show()
    {
        var kind = Source.Kind;
        _pick.Visibility = kind == HomeOnNowSource.Favorites ? Visibility.Collapsed : Visibility.Visible;
        if (kind == HomeOnNowSource.Favorites) return;
        var collection = kind == HomeOnNowSource.Collection;
        var groups = collection ? null : _lists.Groups;
        var failed = collection ? _lists.CollectionsFailed : _lists.GroupsFailed;
        var pending = !failed && (collection ? _lists.Collections == null : _lists.GroupsLoading);
        var paged = groups?.Searchable == true;
        _label.Text = T(collection ? "web.home.rows.onNow.pickCollection" : "web.home.rows.onNow.pickGroup");
        AutomationProperties.SetName(_choices, _label.Text);

        _search.Visibility = paged ? Visibility.Visible : Visibility.Collapsed;
        if (groups != null)
        {
            // A box being typed in is left alone: the search follows it, not the other way round.
            if (_typed.FocusState == FocusState.Unfocused && _typed.Text != groups.Typed) _typed.Text = groups.Typed;
            _pager.Visibility = groups.HasPages ? Visibility.Visible : Visibility.Collapsed;
            if (!groups.Loading)
                _page.Text = T("web.ui.pagination.page", new { page = AdminText.FormatNumber(groups.Page) });
            _previous.IsEnabled = groups.HasPrevious;
            _next.IsEnabled = groups.CanGoNext;
        }

        var options = collection
            ? (_lists.Collections ?? []).Select(row => (Value: row.Id, Label: row.Name)).ToList()
            : (groups?.Names ?? []).Select(name => (Value: name, Label: name)).ToList();
        var fetched = options.Count;
        var picked = collection ? Source.CollectionId : Source.Group;
        // A saved choice the list does not hold says so once it is read, rather than an empty box.
        if (picked != null && options.All(option => option.Value != picked))
            options.Add((picked, paged ? picked
                : T(failed ? "web.home.rows.onNow.loadFailed" : pending ? "web.home.rows.onNow.loading" : "web.home.rows.onNow.unavailable")));

        _filling = true;
        if (!_shown.SequenceEqual(options))
        {
            _shown = options;
            _choices.Items.Clear();
            foreach (var (value, label) in options) _choices.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        }
        _choices.SelectedItem = _choices.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, picked));
        _choices.IsEnabled = options.Count > 0 && !(paged && pending);
        _filling = false;

        _state.Text = pending ? T("web.home.rows.onNow.loading")
            : failed ? T("web.home.rows.onNow.loadFailed")
            : fetched > 0 ? ""
            : paged ? T("web.ui.select.noMatches")
            : T(collection ? "web.home.rows.onNow.noCollections" : "web.home.rows.onNow.noGroups");
        _retry.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
    }
}
