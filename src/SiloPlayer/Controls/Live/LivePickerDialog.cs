using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Helpers;
using SiloPlayer.ViewModels;
using Windows.System;

namespace SiloPlayer.Controls.Live;

/// <summary>A row of a picker's list. A heading has no choice.</summary>
internal sealed record LivePickRow(string Name, string? Count, string SpokenCount, bool Heading, bool Chosen, Action? Choose);

/// <summary>
/// A box to type in over a list to pick from (WebUI <c>GroupPicker</c>). A lineup can have thousands of groups, so only the rows in
/// view are made. Focus stays in the box: the arrows, Page Up and Down, and Home and End while it is empty move through the list,
/// and Enter picks. What is in use is marked, and in the middle of the list as it opens. Headings are passed over.
/// </summary>
internal sealed class LivePickList : Grid
{
    private const double RowHeight = 44;

    private readonly TextBox _box;
    private readonly ScrollViewer _scroll;
    private readonly LiveVirtualPanel _list;
    private readonly TextBlock _none = LiveUi.Text(14, brush: "SecondaryTextBrush", lines: 3);
    private readonly Func<string, IReadOnlyList<LivePickRow>> _rowsFor;
    private IReadOnlyList<LivePickRow> _rows = [];
    private int _active;
    private bool _opened, _center;

    /// <param name="rowsFor">The rows the typing leaves. The first is there whatever is typed when <paramref name="firstStays"/>.</param>
    internal LivePickList(string find, string title, string none, Func<string, IReadOnlyList<LivePickRow>> rowsFor, bool firstStays)
    {
        _rowsFor = rowsFor;
        FirstStays = firstStays;
        RowDefinitions.Add(new() { Height = LiveUi.Auto });
        RowDefinitions.Add(new() { Height = LiveUi.Star });
        RowSpacing = 8;
        (var field, _box) = LiveSearchField.Create(find, 40);
        Children.Add(field);
        _list = new LiveVirtualPanel(() => new Row(this), (place, index) => ((Row)place).Show(index)) { PlaceHeight = _ => RowHeight, Reach = 200 };
        AutomationProperties.SetName(_list, title);
        _none.Text = none;
        (_none.TextAlignment, _none.Margin, _none.VerticalAlignment) = (TextAlignment.Center, new(12, RowHeight + 24, 12, 0), VerticalAlignment.Top);
        // The bar's room is always there: the rows keep their width as typing makes them few.
        _list.Margin = new(0, 0, 12, 0);
        _scroll = new ScrollViewer { Content = _list, HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        SmoothWheelScrolling.Attach(_scroll);
        Children.Add(_scroll.At(1));
        Children.Add(_none.At(1));
        _box.TextChanged += (_, _) => { if (_opened) Filter(); };
        _box.PreviewKeyDown += OnKey;
        _scroll.SizeChanged += (_, _) =>
        {
            if (_opened || _scroll.ActualHeight <= 0) return;
            _opened = true;
            CenterActive();
        };
        _list.SizeChanged += (_, _) => { if (_center) CenterActive(); };
        Fill();
    }

    private bool FirstStays { get; }
    internal TextBox Box => _box;

    /// <summary>The list is another one: it stands on what is in use again.</summary>
    internal void Reopen()
    {
        Fill();
        CenterActive();
    }

    /// <summary>Puts what is in use in the middle, once the list has the height of its rows: it cannot scroll further than it is long.</summary>
    private void CenterActive()
    {
        _center = Math.Abs(_list.ActualHeight - _rows.Count * RowHeight) > 1;
        if (!_center) DispatcherQueue.TryEnqueue(() => _scroll.ChangeView(null, Math.Max(0, _active * RowHeight - (_scroll.ViewportHeight - RowHeight) / 2), null, true));
    }

    /// <summary>The rows changed under the same typing.</summary>
    internal void Refresh()
    {
        _rows = _rowsFor(_box.Text);
        _active = OptionAt(_active, 1);
        Draw();
    }

    private void Filter()
    {
        Fill();
        _scroll.ChangeView(null, 0, null, true);
    }

    private void Fill()
    {
        _rows = _rowsFor(_box.Text);
        // Where the arrows are: on what is in use as the picker opens, on the first match once typing starts.
        var typed = _box.Text.Trim().Length > 0;
        var at = -1;
        for (var index = 0; index < _rows.Count && at < 0; index++)
            if (!_rows[index].Heading && (typed ? index > 0 || !FirstStays : _rows[index].Chosen)) at = index;
        _active = OptionAt(Math.Max(0, at), 1);
        Draw();
    }

    private bool NothingMatches => _box.Text.Trim().Length > 0 && _rows.Count == (FirstStays ? 1 : 0);

    private void Draw()
    {
        _none.Show(NothingMatches);
        _list.Count = _rows.Count;
        _list.Refresh();
    }

    /// <summary>The option nearest to a place, looking the way the arrows went first: headings cannot be pointed at.</summary>
    private int OptionAt(int index, int step)
    {
        var last = _rows.Count - 1;
        foreach (var direction in new[] { step, -step })
            for (var at = Math.Clamp(index, 0, Math.Max(0, last)); at >= 0 && at <= last; at += direction)
                if (!_rows[at].Heading) return at;
        return 0;
    }

    private void OnKey(object sender, KeyRoutedEventArgs args)
    {
        if (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)
            || Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) return;
        var page = Math.Max(1, (int)(_scroll.ViewportHeight / RowHeight) - 1);
        var empty = _box.Text.Length == 0;
        switch (args.Key)
        {
            case VirtualKey.Down: MoveTo(_active + 1, 1); break;
            case VirtualKey.Up: MoveTo(_active - 1, -1); break;
            case VirtualKey.PageDown: MoveTo(_active + page, 1); break;
            case VirtualKey.PageUp: MoveTo(_active - page, -1); break;
            case VirtualKey.Home when empty: MoveTo(0, 1); break;
            case VirtualKey.End when empty: MoveTo(_rows.Count - 1, -1); break;
            // Nothing has the name typed: Enter must not pick the first entry for a slip of the hand.
            case VirtualKey.Enter: if (!NothingMatches && _active < _rows.Count) _rows[_active].Choose?.Invoke(); break;
            default: return;
        }
        args.Handled = true;
    }

    private void MoveTo(int index, int step)
    {
        var next = OptionAt(index, step);
        if (next == _active) return;
        _active = next;
        _list.Refresh();
        var top = _active * RowHeight;
        if (top < _scroll.VerticalOffset) _scroll.ChangeView(null, top, null, true);
        else if (top + RowHeight > _scroll.VerticalOffset + _scroll.ViewportHeight) _scroll.ChangeView(null, top + RowHeight - _scroll.ViewportHeight, null, true);
        // The box keeps the focus, so what the arrows are on has to be said.
        var row = _rows[_active];
        (FrameworkElementAutomationPeer.FromElement(_box) ?? FrameworkElementAutomationPeer.CreatePeerForElement(_box))?.RaiseNotificationEvent(AutomationNotificationKind.Other,
            AutomationNotificationProcessing.MostRecent, row.Name + (row.SpokenCount.Length > 0 ? ", " + row.SpokenCount : ""), "live-pick");
    }

    private sealed class Row : UserControl
    {
        private readonly LivePickList _owner;
        private readonly Button _button;
        private readonly Canvas _check = LiveIcon.Create("check");
        private readonly TextBlock _name = LiveUi.Text(14).Foreign(), _count = LiveUi.Text(12, brush: "SecondaryTextBrush").Tabular();
        private readonly TextBlock _heading = LiveUi.Text(12, FontWeights.SemiBold, "SecondaryTextBrush");
        private int _index;

        internal Row(LivePickList owner)
        {
            _owner = owner;
            IsTabStop = false;
            var content = LiveUi.Columns(8, new(16), LiveUi.Star, LiveUi.Auto);
            _check.VerticalAlignment = _name.VerticalAlignment = _count.VerticalAlignment = VerticalAlignment.Center;
            content.Children.Add(_check);
            content.Children.Add(_name.At(column: 1));
            content.Children.Add(_count.At(column: 2));
            _button = new Button
            {
                // A press picks; the focus stays in the box, where the keys are.
                Style = LiveUi.StyleOf("GhostButtonStyle"), AllowFocusOnInteraction = false, IsTabStop = false, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new(12, 0, 12, 0), CornerRadius = new(12), MinHeight = 0, Content = content,
            };
            _button.Click += (_, _) => { if (_index < _owner._rows.Count) _owner._rows[_index].Choose?.Invoke(); };
            (_heading.VerticalAlignment, _heading.Margin) = (VerticalAlignment.Bottom, new(12, 0, 12, 6));
            Content = new Grid { Children = { _button, _heading } };
        }

        internal void Show(int index)
        {
            _index = index;
            if (index >= _owner._rows.Count) return;
            var row = _owner._rows[index];
            _button.Show(!row.Heading);
            _heading.Show(row.Heading);
            if (row.Heading)
            {
                _heading.Set(AppStrings.Uppercase(row.Name));
                return;
            }
            _name.Set(row.Name);
            _name.FontWeight = row.Chosen ? FontWeights.SemiBold : FontWeights.Normal;
            _count.Set(row.Count ?? "");
            _check.Opacity = row.Chosen ? 1 : 0;
            var active = index == _owner._active;
            _button.Background = active ? LiveUi.Resource("AccentBackgroundBrush") : LiveUi.Clear;
            _button.BorderThickness = new(active ? 1 : 0);
            _button.BorderBrush = LiveUi.Resource("RingBrush");
            _button.Named(row.Name + (row.SpokenCount.Length > 0 ? ", " + row.SpokenCount : ""));
            AutomationProperties.SetItemStatus(_button, row.Chosen ? "Selected" : "");
        }
    }
}

/// <summary>The rounded box the page and its pickers search with: a magnifier, the text, and a cross while it holds any.</summary>
internal static class LiveSearchField
{
    internal static (Border Field, TextBox Box) Create(string name, double height, Button? clear = null)
    {
        var box = new TextBox
        {
            PlaceholderText = name, BorderThickness = new(0), Background = LiveUi.Clear, Padding = new(0, 0, 0, 0), MinHeight = 0, FontSize = 14, VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center, MaxLength = TvListFilter.SearchMaxLength, IsSpellCheckEnabled = false,
        };
        // The box is the field's own: it draws no ground or line of its own in any state.
        foreach (var state in new[] { "", "PointerOver", "Focused", "Disabled" })
        {
            box.Resources["TextControlBackground" + state] = LiveUi.Clear;
            box.Resources["TextControlBorderBrush" + state] = LiveUi.Clear;
        }
        box.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
        OwnClearButton.SetReplacesBuiltIn(box, true);
        box.Named(name);
        var content = LiveUi.Columns(8, LiveUi.Auto, LiveUi.Star, LiveUi.Auto);
        var icon = LiveIcon.Create("search", 16, LiveUi.Resource("SecondaryTextBrush"));
        icon.VerticalAlignment = VerticalAlignment.Center;
        content.Children.Add(icon);
        content.Children.Add(box.At(column: 1));
        if (clear != null) content.Children.Add(clear.At(column: 2));
        var field = new Border
        {
            Height = height, CornerRadius = new(height / 2), BorderThickness = new(1), BorderBrush = LiveUi.Resource("InputBorderBrush"), Background = LiveUi.Resource("AppBackgroundBrush"),
            Padding = new(12, 0, 12, 0), Child = content,
        };
        box.GotFocus += (_, _) => field.BorderBrush = LiveUi.Resource("RingBrush");
        box.LostFocus += (_, _) => field.BorderBrush = LiveUi.Resource("InputBorderBrush");
        field.Tapped += (_, args) => { if (!ReferenceEquals(args.OriginalSource, box)) box.Focus(FocusState.Pointer); };
        return (field, box);
    }
}

/// <summary>The profile's collections and the lineup's groups in one dialog (WebUI <c>GroupsDialog</c>): pick one, or every channel, and it closes.</summary>
internal static class LivePickerDialog
{
    internal static LiveOverlay Create(XamlRoot root, LiveViewModel model, Func<Control?> returnFocus)
    {
        // With no group in the lineup, or none offered, the words are of collections alone.
        var both = model.Groups?.Count != 0;
        var collections = model.Collections;
        var groups = model.Groups;
        var title = both ? LiveStrings.Get("web.tv.picker.title", "Collections and groups") : LiveStrings.Get("web.tv.picker.collections", "Collections");
        LiveOverlay? overlay = null;
        var list = new LivePickList(both ? LiveStrings.Get("web.tv.picker.find", "Find a collection or group") : LiveStrings.Get("web.tv.picker.findCollection", "Find a collection"), title,
            both ? LiveStrings.Get("web.tv.picker.none", "No collection or group has that name") : LiveStrings.Get("web.tv.picker.noCollection", "No collection has that name"), Rows, firstStays: true);
        var content = new Grid { RowSpacing = 12 };
        content.RowDefinitions.Add(new() { Height = LiveUi.Auto });
        content.RowDefinitions.Add(new() { Height = LiveUi.Star });
        content.Children.Add(new LiveDialogHead(title, null, () => overlay!.Close()));
        content.Children.Add(list.At(1));
        overlay = new(root, title, content, LiveOverlay.Centered(544)) { ReturnFocus = returnFocus };
        model.Changed += Update;
        overlay.Closed += () => model.Changed -= Update;
        overlay.Open(() => list.Box);
        return overlay;

        void Update()
        {
            if (ReferenceEquals(collections, model.Collections) && ReferenceEquals(groups, model.Groups)) return;
            (collections, groups) = (model.Collections, model.Groups);
            list.Reopen();
        }

        // Chosen before the dialog goes, so the focus returns to the control as it is then.
        Action Pick(Action choose) => () => { choose(); overlay!.Close(); };

        List<LivePickRow> Rows(string typed)
        {
            var collectionId = model.Browse.CollectionId;
            var group = model.Browse.Group;
            var foundCollections = TvGroups.Matching(collections?.Items ?? [], collection => collection.Name, typed);
            var foundGroups = TvGroups.Matching(groups ?? [], candidate => candidate.Name, typed);
            // Each kind under its heading when both are listed.
            var headed = foundCollections.Count > 0 && foundGroups.Count > 0;
            var rows = new List<LivePickRow> { new(LiveStrings.Get("web.tv.picker.all", "All channels"), null, "", false, collectionId == null && group == null, Pick(model.DropPick)) };
            void Head(string text) { if (headed) rows.Add(new(text, null, "", true, false, null)); }
            Head(LiveStrings.Get("web.tv.picker.collections", "Collections"));
            foreach (var collection in foundCollections)
                rows.Add(new(collection.Name, LiveStrings.Count(collection.ChannelCount), LiveStrings.Channels(collection.ChannelCount), false, collection.Id == collectionId, Pick(() => model.PickCollection(collection.Id))));
            Head(LiveStrings.Get("web.tv.groups.title", "Groups"));
            foreach (var found in foundGroups)
                rows.Add(new(found.Name, LiveStrings.Count(found.ChannelCount), LiveStrings.Channels(found.ChannelCount), false, collectionId == null && TvGroups.Same(found.Name, group), Pick(() => model.PickGroup(found.Name))));
            return rows;
        }
    }
}
