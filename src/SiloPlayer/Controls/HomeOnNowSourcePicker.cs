using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.HomeOnNow;

namespace SiloPlayer.Controls;

/// <summary>
/// The channels an On Now row shows: the profile's favorites, one TV collection or one group, picked from what the
/// profile is shown (official <c>OnNowSourcePicker</c>). It says when Live TV is off, and while a list loads, has
/// nothing or failed.
/// </summary>
internal sealed class HomeOnNowSourcePicker : StackPanel
{
    private readonly Action _changed;
    private readonly HomeOnNowStore? _store = App.Services.GetService<HomeOnNowStore>();
    private readonly TextBlock _off = Status();
    private readonly StackPanel _pick = new() { Spacing = 6 };
    private readonly TextBlock _label = new() { FontSize = 14, FontWeight = FontWeights.Medium };
    private readonly ComboBox _choices = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly StackPanel _state = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly TextBlock _stateText = Status();
    private readonly Button _retry = new() { FontSize = 13 };
    private readonly Dictionary<string, IReadOnlyList<(string Value, string Label)>> _lists = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loading = new(StringComparer.Ordinal);
    private bool? _available;
    private bool _filling;

    internal HomeOnNowSourcePicker(HomeOnNowSource source, Action changed)
    {
        Name = "HomeOnNowSource";
        Spacing = 8;
        Source = source;
        _changed = changed;
        Children.Add(new TextBlock { Text = HomeOnNowText.T("web.home.rows.onNow.source", "Channels"), FontSize = 14, FontWeight = FontWeights.Medium });
        _off.Text = HomeOnNowText.T("web.home.rows.onNow.tvOff", "Live is off or unavailable to this profile, so this row is empty.");
        _off.Visibility = Visibility.Collapsed;
        Children.Add(_off);

        var group = Guid.NewGuid().ToString("N");
        foreach (var (kind, label) in new[]
        {
            (HomeOnNowSource.Favorites, HomeOnNowText.T("web.home.rows.onNow.favorites", "Favorite channels")),
            (HomeOnNowSource.Collection, HomeOnNowText.T("web.home.rows.onNow.collection", "A TV collection")),
            (HomeOnNowSource.GroupKind, HomeOnNowText.T("web.home.rows.onNow.group", "A group of channels")),
        })
        {
            var choice = new RadioButton
            {
                Content = label, Tag = kind, GroupName = group, IsChecked = source.Kind == kind,
                HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(10, 6, 10, 6),
                BorderThickness = new Thickness(1), BorderBrush = HomeOnNowCard.Theme("BorderBrush"), CornerRadius = new CornerRadius(12),
            };
            AutomationProperties.SetName(choice, label);
            choice.Checked += (_, _) => Select(HomeOnNowSource.From(kind, null, null));
            Children.Add(choice);
        }

        AutomationProperties.SetName(_choices, _label.Text);
        _choices.SelectionChanged += (_, _) =>
        {
            if (_filling || _choices.SelectedItem is not ComboBoxItem { Tag: string value }) return;
            Source = HomeOnNowSource.From(Source.Kind, value, value);
            _changed();
        };
        _retry.Content = HomeOnNowText.T("common.retry", "Retry");
        _retry.Click += (_, _) => { _failed.Remove(Source.Kind); _ = LoadAsync(Source.Kind); };
        _state.Children.Add(_stateText);
        _state.Children.Add(_retry);
        _pick.Children.Add(_label);
        _pick.Children.Add(_choices);
        _pick.Children.Add(_state);
        Children.Add(_pick);
        Show();
        _ = StartAsync();
    }

    internal HomeOnNowSource Source { get; private set; }

    private static TextBlock Status() => new() { FontSize = 14, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Foreground = HomeOnNowCard.Theme("SecondaryTextBrush") };

    private void Select(HomeOnNowSource source)
    {
        if (source.Kind == Source.Kind) return;
        Source = source;
        Show();
        _ = LoadAsync(source.Kind);
        _changed();
    }

    private async Task StartAsync()
    {
        if (_store == null) return;
        try { _available = await _store.GetCapabilitiesAsync(_store.Api.Client.CaptureContext()) is { Available: true }; }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            _available = null;
        }
        _off.Visibility = _available == false ? Visibility.Visible : Visibility.Collapsed;
        Show();
        await LoadAsync(Source.Kind);
    }

    private async Task LoadAsync(string kind)
    {
        if (_store == null || _available == false || kind == HomeOnNowSource.Favorites || _lists.ContainsKey(kind) || !_loading.Add(kind)) return;
        _failed.Remove(kind);
        Show();
        try
        {
            var context = _store.Api.Client.CaptureContext();
            _lists[kind] = kind == HomeOnNowSource.Collection
                ? (await _store.Api.GetCollectionsAsync(context)).Select(item => (item.Id, item.Name)).ToList()
                : (await _store.Api.GetGroupNamesAsync(context)).Select(name => (name, name)).ToList();
        }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            _failed.Add(kind);
        }
        finally
        {
            _loading.Remove(kind);
            Show();
        }
    }

    private void Show()
    {
        var kind = Source.Kind;
        _pick.Visibility = kind == HomeOnNowSource.Favorites ? Visibility.Collapsed : Visibility.Visible;
        if (kind == HomeOnNowSource.Favorites) return;
        var collection = kind == HomeOnNowSource.Collection;
        _label.Text = collection ? HomeOnNowText.T("web.home.rows.onNow.pickCollection", "TV collection")
            : HomeOnNowText.T("web.home.rows.onNow.pickGroup", "Group");
        AutomationProperties.SetName(_choices, _label.Text);

        var known = _lists.TryGetValue(kind, out var list);
        var failed = _failed.Contains(kind);
        var options = (list ?? []).ToList();
        var picked = collection ? Source.CollectionId : Source.Group;
        // A saved choice the list does not hold says so once it is read, rather than an empty box.
        if (picked != null && options.All(option => option.Value != picked))
            options.Add((picked, failed ? LoadFailed() : !known && _available != false ? Loading()
                : HomeOnNowText.T("web.home.rows.onNow.unavailable", "No longer available")));

        _filling = true;
        _choices.Items.Clear();
        foreach (var (value, label) in options) _choices.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        _choices.SelectedItem = _choices.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, picked));
        _choices.IsEnabled = options.Count > 0;
        _filling = false;

        var state = _available == false ? null
            : failed ? LoadFailed()
            : !known ? Loading()
            : list!.Count > 0 ? null
            : collection ? HomeOnNowText.T("web.home.rows.onNow.noCollections", "There are no TV collections to pick.")
            : HomeOnNowText.T("web.home.rows.onNow.noGroups", "None of your channels belong to a group.");
        _state.Visibility = state == null ? Visibility.Collapsed : Visibility.Visible;
        _stateText.Text = state ?? "";
        _retry.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string Loading() => HomeOnNowText.T("web.home.rows.onNow.loading", "Loading\u2026");
    private static string LoadFailed() => HomeOnNowText.T("web.home.rows.onNow.loadFailed", "Couldn't load the list.");
}
