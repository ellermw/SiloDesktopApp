using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Controls.Live;

/// <summary>
/// Every collection the profile is offered, the ones it hid included, each with a switch that shows or hides it (WebUI
/// <c>CollectionsDialog</c>). Hiding is the profile's own mark: it changes what its lists show and nothing it may watch.
/// </summary>
internal sealed class LiveCollectionsDialog
{
    private readonly LiveViewModel _model;
    private readonly TvRead<TvCollectionList>.TvWatch _watch;
    private readonly StackPanel _body = new() { MinHeight = 112 };
    private readonly Dictionary<string, (TextBlock Name, TextBlock Facts, ToggleSwitch Switch)> _rows = new(StringComparer.Ordinal);
    private readonly LiveOverlay _overlay;
    private bool _drawing;

    internal LiveCollectionsDialog(XamlRoot root, LiveViewModel model, TvReadCoordinator reads, Func<Control?> returnFocus)
    {
        _model = model;
        var title = LiveStrings.Get("web.tv.collections.title", "Collections");
        var content = new Grid { RowSpacing = 16 };
        content.RowDefinitions.Add(new() { Height = LiveUi.Auto });
        content.RowDefinitions.Add(new() { Height = LiveUi.Auto });
        content.Children.Add(new LiveDialogHead(title, LiveStrings.Get("web.tv.collections.description", "Turn a collection off to take its channels out of your guide. Favorite channels stay."), () => _overlay!.Close()));
        var scroll = ScrollbarGutter.Reserve(new ScrollViewer { Content = _body, HorizontalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        content.Children.Add(scroll.At(1));
        _overlay = new(root, title, content, (surface, width, tall) =>
        {
            LiveOverlay.Centered()(surface, width, tall);
            scroll.MaxHeight = Math.Max(80, tall * .85 - 190);
        }) { ReturnFocus = returnFocus };
        // Told on any thread.
        var here = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        _watch = reads.Collections(includeHidden: true).Watch(() => here.TryEnqueue(() => { if (_overlay.IsOpen) Draw(); }));
        _model.Changed += Draw;
        _overlay.Closed += () =>
        {
            _watch.Dispose();
            _model.Changed -= Draw;
            Closed?.Invoke();
        };
        Draw();
        _overlay.Open();
    }

    internal event Action? Closed;
    internal void Close() => _overlay.Close();

    private void Draw()
    {
        var state = _watch.Read.State;
        if (state.Data == null)
        {
            _rows.Clear();
            _body.Children.Clear();
            if (state.Error is { } error) _body.Children.Add(Said(LiveStrings.Failure(error, LiveStrings.Get("web.tv.collections.loadFailed", "The collections couldn\u2019t be loaded."))));
            else
                for (var at = 0; at < 2; at++)
                {
                    var place = new LiveSkeleton { Margin = new(0, at * 12, 0, 0) };
                    place.Children.Add(LiveSkeleton.Block(40, 8));
                    _body.Children.Add(place);
                }
            return;
        }
        var collections = state.Data.Items;
        if (collections.Count == 0)
        {
            _rows.Clear();
            _body.Children.Clear();
            _body.Children.Add(Said(LiveStrings.Get("web.tv.collections.empty", "There are no collections.")));
            return;
        }
        // The rows stay while a switch is answered; another set of collections is drawn anew.
        if (!_rows.Keys.SequenceEqual(collections.Select(collection => collection.Id)))
        {
            _rows.Clear();
            _body.Children.Clear();
            foreach (var collection in collections) _body.Children.Add(Row(collection, last: ReferenceEquals(collection, collections[^1])));
        }
        _drawing = true;
        foreach (var collection in collections)
        {
            var (name, facts, toggle) = _rows[collection.Id];
            name.Set(collection.Name);
            facts.Set(collection.Hidden ? LiveStrings.Get("web.tv.collections.hidden", "Hidden") : LiveStrings.Channels(collection.ChannelCount));
            toggle.Named(collection.Name);
            // One write at a time: a second would take over the first one's error.
            toggle.IsEnabled = !_model.IsWritingCollection;
            if (!_model.IsWritingCollection) toggle.IsOn = !collection.Hidden;
        }
        _drawing = false;
    }

    private static TextBlock Said(string text)
    {
        var said = LiveUi.Text(14, brush: "SecondaryTextBrush", lineHeight: 20, lines: 4);
        said.Text = text;
        return said;
    }

    private Border Row(TvCollection collection, bool last)
    {
        var name = LiveUi.Text(14, FontWeights.Medium, lineHeight: 20, lines: 3).Foreign();
        var facts = LiveUi.Text(12, brush: "SecondaryTextBrush", lineHeight: 16);
        var toggle = new ToggleSwitch { Style = LiveUi.StyleOf("WebUiToggleSwitchStyle"), VerticalAlignment = VerticalAlignment.Center };
        toggle.Toggled += async (_, _) =>
        {
            // Only the viewer's own press is a write: a switch set to what the server says is not.
            if (_drawing || _watch.Read.State.Data?.Items.Find(held => held.Id == collection.Id)?.Hidden == !toggle.IsOn) return;
            try { await _model.SetCollectionHiddenAsync(collection.Id, hidden: !toggle.IsOn); }
            catch (OperationCanceledException) when (!_model.IsCurrent()) { }
            catch (Exception error)
            {
                App.Services.GetRequiredService<ToastService>().Error(LiveStrings.Failure(error, LiveStrings.Get("web.tv.collections.saveFailed", "Couldn\u2019t update the collection.")));
                Draw();
            }
        };
        _rows[collection.Id] = (name, facts, toggle);
        var row = LiveUi.Columns(16, LiveUi.Star, LiveUi.Auto);
        row.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { name, facts } });
        row.Children.Add(toggle.At(column: 1));
        return new Border { Padding = new(0, 12, 0, 12), BorderBrush = LiveUi.Resource("BorderBrush"), BorderThickness = new(0, 0, 0, last ? 0 : 1), Child = row };
    }
}

/// <summary>
/// Lets the profile choose the zone Live shows its times in: this PC's, or one it names (WebUI <c>TimeZoneDialog</c>). The choice
/// follows the profile to its other devices.
/// </summary>
internal sealed class LiveTimeZoneDialog
{
    private readonly LiveViewModel _model;
    private readonly DateTimeOffset _now;
    private readonly RadioButton _device, _specific;
    private readonly Button _save;
    private readonly LivePickList _list;
    private readonly LiveOverlay _overlay;
    private IReadOnlyList<TvTimeZoneChoice> _zones = [];
    private string _zone;
    private bool _saving;

    internal LiveTimeZoneDialog(XamlRoot root, LiveViewModel model, DateTimeOffset now, Func<Control?> returnFocus)
    {
        _model = model;
        _now = now;
        var chosen = model.Settings?.ChosenZone;
        _zone = chosen ?? model.Zone;
        var title = LiveStrings.Get("web.tv.timeZone.title", "Time zone");
        var live = LiveStrings.Get("web.tv.title", "Live");
        var group = "live-zone-" + Guid.NewGuid().ToString("N");
        _device = Radio(LiveStrings.Get("web.tv.timeZone.device", "Use this device\u2019s time zone"), TvTimeZones.Name(TvTimeZones.DeviceZone, now), group);
        _specific = Radio(LiveStrings.Get("web.tv.timeZone.specific", "Choose a time zone"), "", group);
        (_device.IsChecked, _specific.IsChecked) = (chosen == null, chosen != null);
        _list = new LivePickList(LiveStrings.Get("web.tv.timeZone.specific", "Choose a time zone"), LiveStrings.Get("web.tv.timeZone.specific", "Choose a time zone"), "", Rows, firstStays: false) { Height = 270, Margin = new(28, 0, 0, 0) };
        _specific.Checked += (_, _) => DrawChoice();
        _device.Checked += (_, _) => DrawChoice();

        var cancel = new Button { Style = LiveUi.StyleOf("OutlineButtonStyle"), Content = LiveStrings.Get("common.cancel", "Cancel") };
        _save = new Button { Style = LiveUi.StyleOf("AccentButtonStyle"), Content = LiveStrings.Get("common.save", "Save") };
        var foot = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, _save } };
        var content = new StackPanel
        {
            Spacing = 16,
            Children =
            {
                new LiveDialogHead(title, LiveStrings.Get("web.tv.timeZone.description", $"Choose the time zone this profile\u2019s {live} times are shown in.", ("label", live)), () => _overlay!.Close()),
                _device, new StackPanel { Spacing = 8, Children = { _specific, _list } },
            },
        };
        var dialog = new Grid { RowSpacing = 16 };
        dialog.RowDefinitions.Add(new() { Height = LiveUi.Star });
        dialog.RowDefinitions.Add(new() { Height = LiveUi.Auto });
        dialog.Children.Add(new ScrollViewer { Content = content, HorizontalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        dialog.Children.Add(foot.At(1));
        _overlay = new(root, title, dialog, (surface, width, tall) =>
        {
            LiveOverlay.Centered()(surface, width, tall);
            _list.Height = Math.Clamp(tall * .85 - 330, 120, 270);
        }) { ReturnFocus = returnFocus };
        cancel.Click += (_, _) => _overlay.Close();
        _save.Click += async (_, _) => await SaveAsync();
        _overlay.Closed += () => Closed?.Invoke();
        DrawChoice();
        _overlay.Open(() => _device.IsChecked == true ? _device : _specific);
        _ = NameZonesAsync();
    }

    internal event Action? Closed;
    internal void Close() => _overlay.Close();

    private static RadioButton Radio(string label, string detail, string group)
    {
        var name = LiveUi.Text(14, FontWeights.Medium, lineHeight: 20, lines: 2);
        name.Text = label;
        var words = new StackPanel { Children = { name } };
        if (detail.Length > 0)
        {
            var text = LiveUi.Text(14, brush: "SecondaryTextBrush", lineHeight: 20, lines: 2);
            text.Text = detail;
            words.Children.Add(text);
        }
        var radio = new RadioButton { GroupName = group, Content = words, MinHeight = 0, VerticalContentAlignment = VerticalAlignment.Top };
        AutomationProperties.SetName(radio, detail.Length > 0 ? label + ", " + detail : label);
        return radio;
    }

    // Naming some four hundred zones takes a moment the first time.
    private async Task NameZonesAsync()
    {
        var locale = Core.Localization.AppStrings.FormatCulture;
        _zones = await Task.Run(() => TvTimeZones.Choices(_now, locale));
        if (_overlay.IsOpen) _list.Reopen();
    }

    private IReadOnlyList<LivePickRow> Rows(string typed)
    {
        // Until the others are named, the one in use stands alone.
        var zones = _zones.Count > 0 ? _zones : [new TvTimeZoneChoice(_zone, TvTimeZones.ChoiceLabel(_zone, _now))];
        return [.. TvGroups.Matching(zones, zone => zone.Label + " " + zone.Id.Replace('_', ' '), typed).Select(zone => new LivePickRow(zone.Label, null, "", false, zone.Id == _zone, () =>
        {
            _zone = zone.Id;
            _specific.IsChecked = true;
            _list.Refresh();
        }))];
    }

    private void DrawChoice() => _list.Opacity = _specific.IsChecked == true ? 1 : .6;

    private async Task SaveAsync()
    {
        if (_saving) return;
        var zone = _specific.IsChecked == true ? _zone : null;
        if (_model.ZoneMatches(zone))
        {
            _overlay.Close();
            return;
        }
        _saving = true;
        _save.IsEnabled = false;
        try
        {
            await _model.SaveZoneAsync(zone);
            _overlay.Close();
        }
        catch (Exception error)
        {
            // The server keeps its own list of zones and refuses a name it does not have. Nothing was saved.
            var (label, current) = (TvTimeZones.ChoiceLabel(_zone, _now), TvTimeZones.Name(_model.Zone, _now));
            App.Services.GetRequiredService<ToastService>().Error(zone != null && LivePageSettings.IsZoneRefused(error)
                ? LiveStrings.Get("web.tv.timeZone.refused", $"This server doesn\u2019t know {label}. Times stay in {current}.", ("zone", label), ("current", current))
                : LiveStrings.Failure(error, LiveStrings.Get("web.tv.timeZone.saveFailed", "Couldn\u2019t save the time zone.")));
        }
        finally
        {
            _saving = false;
            _save.IsEnabled = true;
        }
    }
}
