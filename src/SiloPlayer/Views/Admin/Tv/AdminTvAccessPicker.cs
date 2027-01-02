using System.Collections.ObjectModel;
using System.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using Text = SiloPlayer.Core.Services.Admin.AdminTvAccessText;
using U = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// A required pick of one option (official <c>AccessPicker</c>): a labelled box whose list is searched and read a page at a time, with its
/// loading, empty, failed and "more" states. The list opens at its full size, and its rows are virtualized.
/// </summary>
internal sealed class AdminTvAccessPicker : IDisposable
{
    internal delegate Task<AdminTvAccessOptionPage> Reader(string search, string? cursor, CancellationToken ct);

    private const double ListHeight = 300;
    private static readonly TimeSpan SearchDelay = TimeSpan.FromMilliseconds(250);

    private readonly string _placeholder, _id;
    private readonly Reader _read;
    private readonly bool _debounce;
    private readonly TextBlock _value;
    private readonly Button _button;
    private readonly Flyout _flyout;
    private readonly TextBox _search;
    private readonly ListView _list;
    private readonly ObservableCollection<AdminTvAccessOption> _options = [];
    private readonly TextBlock _state = U.Text("", 14, true);
    private readonly StackPanel _failed = new() { Spacing = 8, Padding = new(8) };
    private readonly Button _more;
    private readonly TextBlock _moreFailed = U.Text("", 12);
    private readonly Border _footer;
    private readonly Grid _surface;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _delay;
    private CancellationTokenSource? _reading;
    private string? _next;
    private bool _disposed;

    internal AdminTvAccessPicker(string label, string placeholder, string id, Reader read, bool debounce)
    {
        (_placeholder, _id, _read, _debounce) = (placeholder, id, read, debounce);

        _value = U.Text(placeholder, 14, true, wrap: false);
        _value.TextReadingOrder = TextReadingOrder.DetectFromContent;
        var content = new Grid { ColumnSpacing = 8 };
        content.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        content.Children.Add(_value);
        var chevrons = U.Icon("chevrons-up-down", 16, U.Muted);
        Grid.SetColumn(chevrons, 1);
        content.Children.Add(chevrons);
        _button = U.Named(new Button
        {
            Content = content, Width = 224, Height = 36, MinHeight = 36, Padding = new(12, 0, 10, 0), CornerRadius = new(U.RadiusMd),
            Style = (Style)Application.Current.Resources["OutlineButtonStyle"], HorizontalContentAlignment = HorizontalAlignment.Stretch,
        }, id, label);
        _button.Tag = this;
        // It is a select, and looks like the one beside it.
        _button.Background = LogsNativeUi.Brush("AppBackgroundBrush");
        _button.BorderBrush = LogsNativeUi.Brush("InputBorderBrush");

        _search = U.Named(new TextBox
        {
            PlaceholderText = Text.T("access.picker.search"), Height = 36, MinHeight = 36, FontSize = 14, Margin = new(8),
        }, id + "_Search", Text.T("access.picker.searchLabel", ("label", label)));

        _list = U.Named(new ListView
        {
            ItemsSource = _options, SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = true, Padding = new(4), ItemContainerTransitions = new(),
            ItemTemplate = (DataTemplate)XamlReader.Load("<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><Grid ColumnSpacing=\"8\"/></DataTemplate>"),
        }, id + "_List", label);
        var itemStyle = new Style(typeof(ListViewItem)) { BasedOn = (Style)Application.Current.Resources["DefaultListViewItemStyle"] };
        itemStyle.Setters.Add(new Setter(Control.MinHeightProperty, 32d));
        itemStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 6, 8, 6)));
        itemStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        _list.ItemContainerStyle = itemStyle;
        _list.ContainerContentChanging += FillRow;
        _list.ItemClick += (_, args) => Pick((AdminTvAccessOption)args.ClickedItem);

        _state.HorizontalAlignment = HorizontalAlignment.Center;
        _state.VerticalAlignment = VerticalAlignment.Top;
        _state.Margin = new(0, 12, 0, 0);
        var retry = U.Action(AppStrings.Get("common.tryAgain", fallback: "Try again"), id + "_Retry");
        retry.Click += (_, _) => _ = ReadAsync(null);
        var message = U.Text(Text.T("access.picker.loadFailed"));
        AutomationProperties.SetLiveSetting(message, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
        _failed.Children.Add(message);
        _failed.Children.Add(retry);

        _more = U.Action(Text.T("access.picker.more"), id + "_More", style: "GhostButtonStyle");
        _more.HorizontalAlignment = HorizontalAlignment.Stretch;
        _more.Click += (_, _) => _ = ReadAsync(_next);
        _moreFailed.Text = Text.T("access.picker.moreFailed");
        _moreFailed.Foreground = SiloPlayer.Controls.AdminMonitorUi.Brush("ErrorBrush");
        _moreFailed.Margin = new(12, 0, 12, 4);
        var footer = new StackPanel();
        footer.Children.Add(_moreFailed);
        footer.Children.Add(_more);
        _footer = new Border { Child = footer, Padding = new(4), BorderThickness = new(0, 1, 0, 0), BorderBrush = U.Line };

        // One fixed height for every state, so the list does not move or grow when its answer arrives.
        _surface = new Grid { Height = ListHeight + 52, Width = 352 };
        _surface.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _surface.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        _surface.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var head = new Border { Child = _search, BorderThickness = new(0, 0, 0, 1), BorderBrush = U.Line };
        _surface.Children.Add(head);
        var body = new Grid();
        body.Children.Add(_list);
        body.Children.Add(_state);
        body.Children.Add(_failed);
        Grid.SetRow(body, 1);
        _surface.Children.Add(body);
        Grid.SetRow(_footer, 2);
        _surface.Children.Add(_footer);

        var presenter = new Style(typeof(FlyoutPresenter)) { BasedOn = (Style)Application.Current.Resources["DefaultFlyoutPresenterStyle"] };
        presenter.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
        presenter.Setters.Add(new Setter(Control.MaxWidthProperty, 360d));
        presenter.Setters.Add(new Setter(Control.MaxHeightProperty, 460d));
        presenter.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(U.RadiusLg)));
        presenter.Setters.Add(new Setter(ScrollViewer.HorizontalScrollModeProperty, ScrollMode.Disabled));
        presenter.Setters.Add(new Setter(ScrollViewer.VerticalScrollModeProperty, ScrollMode.Disabled));
        _flyout = new Flyout { Content = _surface, FlyoutPresenterStyle = presenter, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft, AreOpenCloseAnimationsEnabled = false };
        _flyout.Opened += (_, _) => Opened();
        _flyout.Closed += (_, _) => Closed();
        _button.Flyout = _flyout;

        _search.TextChanged += (_, _) => Searched();
        _search.PreviewKeyDown += SearchKey;

        Root = new StackPanel { Spacing = 4 };
        var caption = U.Text(label, 12, medium: true);
        Root.Children.Add(caption);
        Root.Children.Add(_button);
    }

    internal StackPanel Root { get; }
    internal AdminTvAccessOption? Value { get; private set; }
    internal event Action? Picked;

    internal bool IsEnabled
    {
        get => _button.IsEnabled;
        set
        {
            _button.IsEnabled = value;
            if (!value) _flyout.Hide();
        }
    }

    internal void Clear()
    {
        Value = null;
        ShowValue();
    }

    private void ShowValue()
    {
        U.SetText(_value, Value?.Label ?? _placeholder);
        _value.Foreground = Value == null ? U.Muted : U.Ink;
    }

    private void Opened()
    {
        if (_disposed) return;
        _surface.Width = Math.Min(352, Math.Max(240, (_button.XamlRoot?.Size.Width ?? 400) - 32));
        _search.Focus(FocusState.Programmatic);
        _ = ReadAsync(null);
    }

    private void Closed()
    {
        _delay?.Stop();
        _reading?.Cancel();
        _search.Text = "";
        _options.Clear();
        _next = null;
    }

    private void Searched()
    {
        if (_disposed || !_flyout.IsOpen) return;
        _delay?.Stop();
        if (!_debounce)
        {
            _ = ReadAsync(null);
            return;
        }
        _reading?.Cancel();
        _options.Clear();
        Show(loading: true);
        if (_delay == null)
        {
            _delay = _search.DispatcherQueue.CreateTimer();
            _delay.Interval = SearchDelay;
            _delay.IsRepeating = false;
            _delay.Tick += (_, _) => _ = ReadAsync(null);
        }
        _delay.Start();
    }

    /// <summary>What the server takes of a search: at most 200 bytes of it.</summary>
    internal static string SearchText(string value)
    {
        value = value.Trim();
        if (Encoding.UTF8.GetByteCount(value) <= 200) return value;
        var kept = new StringBuilder();
        var bytes = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (bytes > 200) break;
            kept.Append(rune.ToString());
        }
        return kept.ToString();
    }

    private async Task ReadAsync(string? cursor)
    {
        if (_disposed) return;
        _reading?.Cancel();
        var reading = _reading = new CancellationTokenSource();
        if (cursor == null)
        {
            _options.Clear();
            Show(loading: true);
        }
        else _more.IsEnabled = false;
        AdminTvAccessOptionPage page;
        try { page = await _read(SearchText(_search.Text), cursor, reading.Token); }
        catch (Exception) when (!reading.IsCancellationRequested && !_disposed)
        {
            if (cursor == null) Show(failed: true);
            else
            {
                _more.IsEnabled = true;
                U.Show(_moreFailed, true);
                U.Relabel(_more, AppStrings.Get("common.tryAgain", fallback: "Try again"));
            }
            return;
        }
        catch (Exception) { return; }
        if (reading.IsCancellationRequested || _disposed) return;
        foreach (var option in page.Items) _options.Add(option);
        _next = page.Next;
        Show();
    }

    private void Show(bool loading = false, bool failed = false)
    {
        U.SetText(_state, loading ? Text.T("access.picker.loading") : Text.T("access.picker.none"));
        U.Show(_state, loading || !failed && _options.Count == 0);
        U.Show(_failed, failed);
        U.Show(_list, !loading && !failed);
        U.Show(_footer, !loading && !failed && _next != null);
        U.Show(_moreFailed, false);
        U.Relabel(_more, Text.T("access.picker.more"));
        _more.IsEnabled = true;
    }

    private void FillRow(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.ItemContainer.ContentTemplateRoot is not Grid row) return;
        var option = (AdminTvAccessOption)args.Item;
        row.Children.Clear();
        if (row.ColumnDefinitions.Count == 0)
        {
            row.ColumnDefinitions.Add(new() { Width = new(16) });
            row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        }
        var check = U.Icon("check", 16);
        check.VerticalAlignment = VerticalAlignment.Top;
        check.Margin = new(0, 2, 0, 0);
        check.Opacity = Value?.Id == option.Id ? 1 : 0;
        row.Children.Add(check);
        var copy = new StackPanel();
        var label = U.Text(option.Label);
        label.TextReadingOrder = TextReadingOrder.DetectFromContent;
        copy.Children.Add(label);
        if (option.Detail != null) copy.Children.Add(U.Text(option.Detail, 12, true));
        Grid.SetColumn(copy, 1);
        row.Children.Add(copy);
        AutomationProperties.SetName(args.ItemContainer, option.Detail == null ? option.Label : option.Label + " " + option.Detail);
        AutomationProperties.SetAutomationId(args.ItemContainer, _id + "_Option_" + option.Id);
    }

    private void SearchKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is Windows.System.VirtualKey.Down or Windows.System.VirtualKey.Up)
        {
            args.Handled = true;
            if (_options.Count == 0) return;
            var step = args.Key == Windows.System.VirtualKey.Down ? 1 : -1;
            var at = _list.SelectedIndex;
            _list.SelectedIndex = Math.Clamp(at < 0 ? step > 0 ? 0 : _options.Count - 1 : at + step, 0, _options.Count - 1);
            _list.ScrollIntoView(_list.SelectedItem);
        }
        else if (args.Key == Windows.System.VirtualKey.Enter)
        {
            args.Handled = true;
            if (_list.SelectedItem is AdminTvAccessOption option) Pick(option);
        }
    }

    internal void Pick(AdminTvAccessOption option)
    {
        Value = option;
        ShowValue();
        _flyout.Hide();
        Picked?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _delay?.Stop();
        _reading?.Cancel();
        _flyout.Hide();
    }
}
