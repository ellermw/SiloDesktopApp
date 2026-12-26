using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Text;
using Windows.System;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Controls;

/// <summary>
/// Tags as removable chips and a text box that adds one (official <c>TagInput</c>). With suggestions (official
/// <c>CustomTagInput</c>) a list opens under the field while it has focus; the field keeps focus while it is used.
/// </summary>
public sealed class MetadataTagsInput : UserControl
{
    private const double SuggestionRowHeight = 32, SuggestionListMaximum = 256, SuggestionListFrame = 10, SuggestionGap = 4;
    private readonly WrapPanel _chips = new() { HorizontalSpacing = 6, VerticalSpacing = 6 };
    private readonly TextBox _input = new() { MinWidth = 80, Width = 140, MinHeight = 22,
        Padding = new Thickness(0), FontSize = 14, BorderThickness = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    private readonly Grid _root = new();
    private readonly List<string> _values;
    private readonly string _placeholderKey;
    private readonly string? _placeholderFallback;
    private readonly Func<string, string> _normalize;
    private IReadOnlyList<string>? _suggestions;
    private bool _suggestionsRequested, _listWanted, _retired;
    private string[] _offered = [];
    private Popup? _popup;
    private Border? _listFrame;
    private ListView? _list;
    public event EventHandler? Changed;
    public event EventHandler? DraftChanged;
    public string[] Values => _values.ToArray();
    public bool HasPending => !string.IsNullOrWhiteSpace(_input.Text);
    public MetadataTagsInput(IEnumerable<string> values, string placeholderKey, string? placeholderFallback = null, Func<string, string>? normalize = null)
    {
        _placeholderKey = placeholderKey;
        _placeholderFallback = placeholderFallback;
        _normalize = normalize ?? (tag => tag.Trim());
        _values = values.ToList(); MinHeight = 36;
        _root.Children.Add(new Border { Child = _chips, Padding = new Thickness(12, 6, 12, 6), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), MinHeight = 36,
            BorderBrush = (Brush)Application.Current.Resources["BorderBrush"], Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] });
        Content = _root;
        foreach (var key in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused" })
            _input.Resources[key] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        foreach (var key in new[] { "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "TextControlBorderBrushFocused" })
            _input.Resources[key] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Tapped += (_, _) => { _input.Focus(FocusState.Programmatic); OpenList(); };
        Render();
        // Official #4287: IME candidate Enter, Backspace and commas are not tag edits.
        var composition = SiloPlayer.Helpers.ImeCompositionGuard.Attach(_input);
        // The text box takes Up, Down and Backspace itself before KeyDown, so these act first. Backspace removes a chip
        // only when the box was already empty, not when this press empties it.
        _input.PreviewKeyDown += (_, e) =>
        {
            if (HandlePreviewKey(composition, e.Key, e.OriginalKey)) e.Handled = true;
        };
        _input.KeyDown += (_, e) =>
        {
            // Consult the one-shot IME allowance only for keys not already checked in preview.
            if (IsPreviewKey(e.Key) || SiloPlayer.Helpers.ImeCompositionGuard.ShouldIgnore(composition, e)) return;
            if (e.Key == VirtualKey.Enter)
            {
                if (ListShown && _list!.SelectedIndex >= 0) Pick(_offered[_list.SelectedIndex]); else Commit();
                e.Handled = true;
            }
            // Escape closes only the list; a second one reaches the dialog.
            if (e.Key == VirtualKey.Escape && ListShown) { CloseList(); e.Handled = true; }
        };
        _input.GotFocus += (_, _) => OpenList();
        _input.LostFocus += (_, _) => { CloseList(); Commit(); };
        _input.TextChanged += (_, _) =>
        {
            if (!composition.IsComposing && _input.Text.Contains(',')) Commit();
            DraftChanged?.Invoke(this, EventArgs.Empty);
        };
        _input.TextChanged += (_, _) =>
        {
            // Typing moves the highlight off the list, so Enter adds what was typed.
            if (_list != null) _list.SelectedIndex = -1;
            if (_input.Text.Length > 0) OpenList(); else RefreshList();
        };
        SizeChanged += (_, _) => RefreshList();
        Unloaded += (_, _) => CloseList();
    }
    private static bool IsPreviewKey(VirtualKey key) => key is VirtualKey.Back or VirtualKey.Up or VirtualKey.Down;

    private bool HandlePreviewKey(ImeCompositionState composition, VirtualKey key, VirtualKey originalKey)
    {
        if (!IsPreviewKey(key) || composition.ShouldIgnoreKey((int)key, (int)originalKey)) return false;
        if (key == VirtualKey.Back)
        {
            if (_input.Text.Length != 0 || _values.Count == 0) return false;
            _values.RemoveAt(_values.Count - 1); Render(); RefreshList(); Changed?.Invoke(this, EventArgs.Empty);
            return true;
        }
        if (_suggestions == null) return false;
        if (key == VirtualKey.Down && !ListShown) OpenList();
        if (!ListShown) return false;
        var index = _list!.SelectedIndex;
        Highlight(key == VirtualKey.Down ? Math.Min(index + 1, _offered.Length - 1) : Math.Max(index - 1, -1));
        return true;
    }

    public void CommitPending() => Commit();
    public void DiscardPending() => _input.Text = "";
    /// <summary>The visible label that names the text field where tags are typed for assistive technology (official #5118).</summary>
    public void LabelBy(FrameworkElement label) => Microsoft.UI.Xaml.Automation.AutomationProperties.SetLabeledBy(_input, label);
    /// <summary>Names the field where no label of its own does.</summary>
    public void NameInput(string name) => Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_input, name);
    public void SetValues(IEnumerable<string> values)
    {
        _values.Clear(); _values.AddRange(values); Render(); RefreshList();
    }

    /// <summary>
    /// Reads the tags to suggest, once for as long as the field lives. A read that fails leaves a plain field: any tag can
    /// still be typed.
    /// </summary>
    public async Task LoadSuggestionsAsync(Func<CancellationToken, Task<IReadOnlyList<string>>> read, CancellationToken ct)
    {
        if (_retired || _suggestionsRequested) return;
        _suggestionsRequested = true;
        try
        {
            var tags = await read(ct);
            if (_retired || ct.IsCancellationRequested) return;
            _suggestions = tags;
            if (_input.FocusState != FocusState.Unfocused) OpenList();
        }
        catch (Exception) { _suggestionsRequested = false; }
    }

    internal void Retire()
    {
        _retired = true;
        CloseList();
        _suggestionsRequested = false;
        _suggestions = null;
        _offered = [];
        if (_list != null) _list.ItemsSource = null;
        DiscardPending();
        SetValues([]);
        IsEnabled = false;
    }

    private void Commit()
    {
        var additions = _input.Text.Split(',').Select(_normalize).Where(value => value.Length > 0).ToArray();
        _input.Text = "";
        foreach (var value in additions) if (!_values.Contains(value)) _values.Add(value);
        if (additions.Length > 0) { Render(); RefreshList(); Changed?.Invoke(this, EventArgs.Empty); }
    }
    private void Pick(string tag)
    {
        tag = _normalize(tag);
        if (tag.Length > 0 && !_values.Contains(tag)) _values.Add(tag);
        _input.Text = "";
        Render(); RefreshList(); Changed?.Invoke(this, EventArgs.Empty);
    }

    private bool ListShown => _popup?.IsOpen == true;

    private void OpenList()
    {
        if (_suggestions == null || !IsLoaded || !IsEnabled || _input.FocusState == FocusState.Unfocused) return;
        _listWanted = true;
        RefreshList();
    }

    private void CloseList()
    {
        _listWanted = false;
        if (_popup != null) _popup.IsOpen = false;
    }

    private void RefreshList()
    {
        if (!_listWanted || _suggestions == null || XamlRoot == null) return;
        var offered = CustomTags.Offered(_suggestions, _values, _input.Text).ToArray();
        if (offered.Length == 0) { _offered = []; if (_popup != null) _popup.IsOpen = false; return; }
        EnsureList();
        if (!offered.SequenceEqual(_offered, StringComparer.Ordinal)) { _offered = offered; _list!.ItemsSource = offered; }
        PlaceList();
        if (!_popup!.IsOpen)
        {
            _list!.SelectedIndex = -1;
            _popup.IsOpen = true;
        }
    }

    private void Highlight(int index)
    {
        _list!.SelectedIndex = index;
        if (index >= 0) _list.ScrollIntoView(_offered[index]);
    }

    /// <summary>Under the field at its width, or above it when the dialog leaves more room there; sized before it opens.</summary>
    private void PlaceList()
    {
        var wanted = Math.Min(SuggestionListMaximum, _offered.Length * SuggestionRowHeight + SuggestionListFrame);
        var origin = TransformToVisual(null).TransformPoint(default);
        double top = 0, bottom = XamlRoot.Size.Height;
        for (var node = VisualTreeHelper.GetParent(this); node != null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is not ScrollViewer viewer) continue;
            var start = viewer.TransformToVisual(null).TransformPoint(default).Y;
            top = Math.Max(top, start); bottom = Math.Min(bottom, start + viewer.ActualHeight);
            break;
        }
        var below = bottom - (origin.Y + ActualHeight) - SuggestionGap;
        var above = origin.Y - top - SuggestionGap;
        var flip = below < wanted && above > below;
        var height = Math.Max(SuggestionRowHeight + SuggestionListFrame, Math.Min(wanted, flip ? above : below));
        _listFrame!.Width = ActualWidth;
        _listFrame.Height = height;
        _popup!.VerticalOffset = flip ? -(height + SuggestionGap) : ActualHeight + SuggestionGap;
    }

    private void EnsureList()
    {
        if (_popup != null) return;
        var list = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = true, IsTabStop = false, AllowFocusOnInteraction = false,
            Padding = new Thickness(4), ItemContainerTransitions = new TransitionCollection(),
            ItemTemplate = (DataTemplate)XamlReader.Load("<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'>" +
                "<TextBlock Text='{Binding}' FontSize='14' TextTrimming='CharacterEllipsis' TextReadingOrder='DetectFromContent'/></DataTemplate>"),
        };
        var style = new Style(typeof(ListViewItem));
        if (Application.Current.Resources.TryGetValue("DefaultListViewItemStyle", out var basis) && basis is Style inherited) style.BasedOn = inherited;
        style.Setters.Add(new Setter(MinHeightProperty, SuggestionRowHeight));
        style.Setters.Add(new Setter(HeightProperty, SuggestionRowHeight));
        style.Setters.Add(new Setter(MinWidthProperty, 0d));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 0, 8, 0)));
        style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(4)));
        style.Setters.Add(new Setter(IsTabStopProperty, false));
        style.Setters.Add(new Setter(AllowFocusOnInteractionProperty, false));
        list.ItemContainerStyle = style;
        var highlight = (Brush)Application.Current.Resources["SurfaceRaisedBrush"];
        foreach (var key in new[] { "ListViewItemBackgroundPointerOver", "ListViewItemBackgroundPressed", "ListViewItemBackgroundSelected",
            "ListViewItemBackgroundSelectedPointerOver", "ListViewItemBackgroundSelectedPressed" }) list.Resources[key] = highlight;
        list.Resources["ListViewItemSelectionIndicatorVisualEnabled"] = false;
        list.ItemClick += (_, e) => { if (e.ClickedItem is string tag) Pick(tag); };
        list.ContainerContentChanging += (_, e) => { e.ItemContainer.PointerMoved -= HoverSuggestion; e.ItemContainer.PointerMoved += HoverSuggestion; };
        _list = list;
        _listFrame = new Border
        {
            Child = list, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), RequestedTheme = ActualTheme,
            BorderBrush = (Brush)Application.Current.Resources["BorderBrush"], Background = (Brush)Application.Current.Resources["SurfaceBrush"],
        };
        _popup = new Popup { Child = _listFrame, IsLightDismissEnabled = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        _root.Children.Add(_popup);
    }

    private void HoverSuggestion(object sender, PointerRoutedEventArgs e)
    {
        if (sender is ListViewItem item && _list!.IndexFromContainer(item) is var index and >= 0 && _list.SelectedIndex != index) _list.SelectedIndex = index;
    }

    private void Render()
    {
        // The text box stays in the tree: taking it out would take its focus with it.
        if (!_chips.Children.Contains(_input)) _chips.Children.Add(_input);
        while (_chips.Children.Count > 1) _chips.Children.RemoveAt(0);
        var position = 0;
        foreach (var value in _values)
        {
            var label = new TextBlock { Text = value, FontSize = 12, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center, TextReadingOrder = TextReadingOrder.DetectFromContent };
            var remove = new Button { Content = WebUiIcon.Create("x", 12, (Brush)Application.Current.Resources["PrimaryTextBrush"]),
                Width = 16, Height = 16, MinWidth = 0, MinHeight = 0, Padding = new Thickness(2), CornerRadius = new CornerRadius(8),
                Style = (Style)Application.Current.Resources["GhostButtonStyle"] };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(remove, "Remove " + value);
            remove.Click += (_, _) => { _values.Remove(value); Render(); RefreshList(); Changed?.Invoke(this, EventArgs.Empty); };
            var contents = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { label, remove } };
            var accent = (SolidColorBrush)Application.Current.Resources["AccentBrush"];
            var chip = new Border { Child = contents, Padding = new Thickness(8, 2, 8, 2), CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(accent.Color) { Opacity = .15 } };
            _chips.Children.Insert(position++, chip);
        }
        RefreshPlaceholder();
    }

    internal void RefreshPlaceholder() => _input.PlaceholderText = _values.Count == 0 ? AppStrings.Get(_placeholderKey, fallback: _placeholderFallback) : "";
}
