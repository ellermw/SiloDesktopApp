using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using Windows.System;

namespace SiloPlayer.Views.Dialogs;

internal sealed partial class EpisodeOrderDialog
{
    private sealed partial class SeasonArranger : Grid
    {
        private readonly EpisodeOrderDialog _owner;
        private readonly SeasonArrangementEditor _model;
        private readonly Grid _summary = new() { Margin = new Thickness(0, 0, 0, 12) };
        private readonly ContentControl _panes = new() { IsTabStop = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            UseSystemFocusVisuals = false };
        private readonly Grid _selection = new() { ColumnSpacing = 8, RowSpacing = 6 };
        private readonly Grid _selectionHeading = new() { ColumnSpacing = 8 };
        private readonly TextBlock _live;
        private readonly TextBlock _selected;
        private readonly TextBlock _dragTip;
        private readonly ComboBox _destinations;
        private readonly Button _clear;
        private readonly Dictionary<string, Control> _focusTargets = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Grid> _seasonCards = new(StringComparer.Ordinal);
        private Grid? _hoveredSeason;
        private ContentControl _episodePane = null!;
        private ScrollViewer? _episodeScroll;
        private ItemsRepeater? _rows;
        private string? _renaming;
        private bool _syncing;
        private bool _busy;
        private (bool Narrow, string Language, string Order)? _layout;
        private string _order = "";
        private string Provider => EpisodeOrderText.ProviderLabel(_model.Provider);
        internal FrameworkElement Toolbar { get; }

        internal SeasonArranger(EpisodeOrderDialog owner, SeasonArrangementEditor model)
        {
            _owner = owner;
            _model = model;
            RegisterDragEvents();
            RowDefinitions.Add(new() { Height = GridLength.Auto });
            RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
            Grid.SetRow(_panes, 1);
            AutomationProperties.SetAutomationId(_summary, "arranger-summary");
            Children.Add(_summary);
            Children.Add(_panes);
            _panes.PreviewKeyDown += (_, args) =>
            {
                if (_panes.FocusState != FocusState.Unfocused && XamlRoot is { } root &&
                    ReferenceEquals(FocusManager.GetFocusedElement(root), _panes) &&
                    args.Key is VirtualKey.Enter or VirtualKey.Space) args.Handled = true;
            };
            _live = owner.Text("", 12);
            _live.Width = _live.Height = 1;
            _live.HorizontalAlignment = HorizontalAlignment.Left;
            _live.VerticalAlignment = VerticalAlignment.Top;
            _live.Opacity = 0;
            _live.IsHitTestVisible = false;
            AutomationProperties.SetLiveSetting(_live, AutomationLiveSetting.Polite);
            AutomationProperties.SetAutomationId(_live, "arranger-announcement");
            Children.Add(_live);
            _selected = owner.Text("", 13, bold: true);
            _dragTip = owner.Text(A("dragTip"), 12, muted: true);
            _dragTip.HorizontalAlignment = HorizontalAlignment.Right;
            _selectionHeading.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            _selectionHeading.ColumnDefinitions.Add(new() { Width = GridLength.Auto, MaxWidth = 240 });
            Grid.SetColumn(_dragTip, 1);
            Grid.SetColumnSpan(_selectionHeading, 2);
            _selectionHeading.Children.Add(_selected);
            _selectionHeading.Children.Add(_dragTip);
            var clearLabel = A("clear");
            _clear = owner.Command(clearLabel, "arranger-clear");
            _clear.Click += (_, _) =>
            {
                if (_busy) return;
                Focus(SeasonId(_model.Active));
                _model.Clear();
                UpdateSelection();
                _owner.RenderArrangementCommands();
            };
            _destinations = new ComboBox { MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetAutomationId(_destinations, "arranger-move-to");
            _destinations.SelectionChanged += (_, _) =>
            {
                if (_syncing || _busy || _destinations.SelectedItem is not ComboBoxItem { Tag: string target }) return;
                if (_model.MoveSelected(target) is not { } moved) return;
                AdminSettingsUi.UpdateLiveText(_live, A("moved", ("count", moved.Count), ("season", _model.Label(moved.Target))));
                if (target == SeasonArrangementEditor.NewSeason) _renaming = moved.Target;
                Draw(_renaming != null ? RenameInputId : SeasonId(_model.Active));
            };
            Toolbar = new Border { Child = _selection, Padding = new Thickness(12, 7, 12, 7),
                Margin = new Thickness(20, 4, 20, 0), CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1), BorderBrush = Brush("BorderBrush"), Background = Brush("SurfaceBrush"),
                Visibility = Visibility.Collapsed };
            AutomationProperties.SetAutomationId(Toolbar, "arranger-selection-toolbar");

            var moveKey = new KeyboardAccelerator { Key = VirtualKey.M, Modifiers = VirtualKeyModifiers.Menu };
            moveKey.Invoked += (_, args) =>
            {
                if (Toolbar.Visibility != Visibility.Visible || _busy) return;
                _destinations.Focus(FocusState.Keyboard);
                _destinations.IsDropDownOpen = true;
                args.Handled = true;
            };
            _destinations.KeyboardAccelerators.Add(moveKey);
        }

        internal void Present(string order, bool busy, bool visible)
        {
            if (busy || !visible) CancelDrag();
            _order = order;
            _busy = busy;
            Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            IsHitTestVisible = visible && !busy;
            Opacity = busy ? .5 : 1;
            if (_layout != (_owner._narrow, AppStrings.Language, order))
            {
                _layout = (_owner._narrow, AppStrings.Language, order);
                Draw();
            }
            else UpdateSelection(rebuild: false);
            foreach (var control in EditorDialogPresentation.Descendants<Control>(this))
                if (control is Button or RadioButton or CheckBox or TextBox) control.IsEnabled = !busy;
            _details?.UpdateUploadState();
        }

        internal void Suspend()
        {
            Present(_order, busy: false, visible: false);
        }

        private void Draw(string? focus = null)
        {
            if (XamlRoot is { } root && FocusManager.GetFocusedElement(root) is Control current &&
                (EditorDialogPresentation.Descendants<Control>(this).Contains(current) ||
                    current == _destinations || current == _clear || _destinations.Items.Contains(current)))
            {
                focus ??= AutomationProperties.GetAutomationId(current);
                // Hold focus on a stable, non-command element during a structural edit.
                _panes.IsTabStop = true;
                _panes.Focus(FocusState.Keyboard);
            }
            _focusTargets.Clear();
            _seasonCards.Clear();
            _hoveredSeason = null;
            _summary.Children.Clear();
            var summary = string.Join(" · ", A("from", ("order", _order)),
                A("seasonCount", ("count", _model.Seasons.Count)), A("episodeCount", ("count", _model.EpisodeCount)));
            var reset = Action(A("startOver"), "arranger-start-over", _owner.RequestStartOver, "rotate-ccw");
            var bar = new Grid { ColumnSpacing = 12, RowSpacing = 6, Margin = new Thickness(0, 0, 0, 4) };
            bar.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            bar.Children.Add(_owner.Text(summary, 12, muted: true));
            if (_owner._narrow)
            {
                bar.RowDefinitions.Add(new() { Height = GridLength.Auto });
                bar.RowDefinitions.Add(new() { Height = GridLength.Auto });
                Grid.SetRow(reset, 1);
            }
            else
            {
                bar.ColumnDefinitions.Add(new() { Width = GridLength.Auto, MaxWidth = 240 });
                Grid.SetColumn(reset, 1);
            }
            bar.Children.Add(reset);
            _summary.Children.Add(new Border { Child = bar, BorderBrush = Brush("BorderBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1) });

            var panes = new Grid { ColumnSpacing = 20, RowSpacing = 14 };
            _episodePane = new ContentControl { IsTabStop = false, Content = Episodes(),
                HorizontalContentAlignment = HorizontalAlignment.Stretch };
            (_seasonScroll, _episodeScroll) = _owner.PlaceEpisodePanes(panes, SeasonNavigation(), _episodePane,
                _owner.Text(A("seasonsHint"), 12, muted: true));
            _panes.Content = panes;
            UpdateSelection();
            _owner.RenderArrangementCommands();
            if (focus != null) Focus(_focusTargets.ContainsKey(focus) ? focus : SeasonId(_model.Active));
        }

        private void ActivateSeason(string id)
        {
            if (id == _model.Active || !_model.Activate(id)) return;

            // Keep the navigation controls mounted. Removing the focused
            // radio from inside Checked interrupts native arrow navigation.
            foreach (var (season, card) in _seasonCards)
                PaintSeasonCard(season, card);
            _episodePane.Content = Episodes();
            _episodeScroll?.ChangeView(null, 0, null, disableAnimation: true);
            UpdateSelection();
            _owner.RenderArrangementCommands();
        }

        private Button Action(string label, string id, Action invoke, string? icon = null, bool iconOnly = false, bool focusTarget = true)
        {
            var command = _owner.Command(label, id);
            command.IsEnabled = !_busy;
            if (icon != null)
            {
                var graphic = WebUiIcon.Create(icon, 14, Brush("SecondaryTextBrush"));
                command.Content = iconOnly ? graphic : ArtworkLine(graphic, 6, (UIElement)command.Content);
            }
            if (iconOnly) ToolTipService.SetToolTip(command, label);
            if (iconOnly)
            {
                command.VerticalAlignment = VerticalAlignment.Center;
                SetPointerSizing(command, coarse =>
                {
                    command.Padding = new Thickness(coarse ? 0 : 6);
                    command.MinWidth = command.MinHeight = coarse ? 44 : 26;
                });
            }
            command.Click += (_, _) =>
            {
                if (!_busy && command.IsLoaded &&
                    (!focusTarget || ReferenceEquals(_focusTargets.GetValueOrDefault(id), command))) invoke();
            };
            if (focusTarget) _focusTargets[id] = command;
            return command;
        }

        private void UpdateSelection(bool rebuild = true)
        {
            Toolbar.Visibility = Visibility == Visibility.Visible && _model.Selected.Count > 0
                ? Visibility.Visible : Visibility.Collapsed;
            _destinations.IsEnabled = _clear.IsEnabled = !_busy;
            if (rebuild && _rows != null)
            {
                _syncing = true;
                foreach (var check in EditorDialogPresentation.Descendants<CheckBox>(_rows))
                    if (check.Tag is string key)
                    {
                        var selected = _model.Selected.Contains(key);
                        check.IsChecked = selected;
                        if (check.Parent is Grid row) PaintEpisodeSelection(row, selected);
                    }
                _syncing = false;
            }
            if (Toolbar.Visibility == Visibility.Collapsed) return;
            _selected.Text = A("selected", ("count", _model.Selected.Count));
            if (!rebuild) return;

            var move = A("moveTo");
            AutomationProperties.SetName(_destinations, move);
            _destinations.PlaceholderText = move;
            ((TextBlock)_clear.Content).Text = A("clear");
            AutomationProperties.SetName(_clear, A("clear"));
            _syncing = true;
            _destinations.Items.Clear();
            _destinations.SelectedIndex = -1;
            foreach (var season in _model.Seasons.Where(season => season.Id != _model.Active))
                AddDestination(season.Id, _model.Label(season.Id));
            if (_model.Active != ArrangeSeasons.Specials)
                AddDestination(ArrangeSeasons.Specials, ArrangeSeasons.SeasonLabel(0));
            AddDestination(SeasonArrangementEditor.NewSeason, A("newSeason"));
            _syncing = false;

            _selection.Children.Clear();
            _selection.ColumnDefinitions.Clear();
            _selection.RowDefinitions.Clear();
            _selection.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            _selection.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            _selection.RowDefinitions.Add(new() { Height = GridLength.Auto });
            _selection.RowDefinitions.Add(new() { Height = GridLength.Auto });
            _dragTip.Text = A("dragTip");
            Grid.SetRow(_destinations, 1);
            Grid.SetRow(_clear, 1);
            Grid.SetColumn(_clear, 1);
            _selection.Children.Add(_selectionHeading);
            _selection.Children.Add(_destinations);
            _selection.Children.Add(_clear);
        }

        private void AddDestination(string id, string label)
        {
            var option = new ComboBoxItem { Tag = id, Content = _owner.Text(label, 13),
                MaxWidth = Math.Max(120, Math.Min(500, _owner._root.Width - 72)) };
            AutomationProperties.SetName(option, label);
            AutomationProperties.SetAutomationId(option, "arranger-destination-" + id);
            option.PreviewKeyDown += (_, args) =>
            {
                if (_busy || !_destinations.IsDropDownOpen || args.Key is not (VirtualKey.Enter or VirtualKey.Space)) return;
                args.Handled = true;
                _destinations.SelectedItem = option;
                _destinations.IsDropDownOpen = false;
            };
            _destinations.Items.Add(option);
        }

        internal void Focus(string id)
        {
            if (!_focusTargets.TryGetValue(id, out var target)) return;
            void RequestFocus()
            {
                if (_focusTargets.GetValueOrDefault(id) != target || !target.IsLoaded || !target.IsEnabled
                    || Visibility != Visibility.Visible) return;
                if (target.Focus(FocusState.Keyboard))
                {
                    _panes.IsTabStop = false;
                    target.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                }
            }
            if (target.IsLoaded)
            {
                RequestFocus();
                return;
            }
            var previous = XamlRoot is { } root ? FocusManager.GetFocusedElement(root) : null;
            target.Loaded += OnLoaded;

            void OnLoaded(object sender, RoutedEventArgs args)
            {
                target.Loaded -= OnLoaded;
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (_focusTargets.GetValueOrDefault(id) != target) return;
                    // An input on the rebuilt list can arrive before this callback.
                    if (XamlRoot is { } activeRoot && FocusManager.GetFocusedElement(activeRoot) is Control current &&
                        current != previous && current != _panes && current != target &&
                        EditorDialogPresentation.Descendants<Control>(this).Contains(current))
                    {
                        _panes.IsTabStop = false;
                        return;
                    }
                    RequestFocus();
                });
            }
        }

        private static string SeasonId(string id) => "arranger-season-" + id;
        private const string RenameInputId = "arranger-rename-field";
    }
}
