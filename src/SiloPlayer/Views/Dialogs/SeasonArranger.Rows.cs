using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using Windows.System;
using Windows.UI.Core;

namespace SiloPlayer.Views.Dialogs;

internal sealed partial class EpisodeOrderDialog
{
    private sealed partial class SeasonArranger
    {
        private StackPanel SeasonNavigation()
        {
            var navigation = new StackPanel { Spacing = 5 };
            _owner.Heading(navigation, A("seasons"), 14);
            foreach (var season in _model.Seasons)
                navigation.Children.Add(SeasonRow(season));

            navigation.Children.Add(Action(A("addSeason"), "arranger-add", () => BeginRename(_model.Add()), "plus"));
            var specials = SeasonChoice(ArrangeSeasons.Specials, _model.Label(ArrangeSeasons.Specials),
                A("specialsMeta", ("count", _model.Specials.Count)));
            navigation.Children.Add(new Border
            {
                BorderBrush = Brush("BorderBrush"), BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(0, 5, 0, 0), Margin = new Thickness(0, 3, 0, 0), Child = specials,
            });
            var empty = _model.Seasons.Where(season => season.EpisodeKeys.Count == 0)
                .Select(season => ArrangeSeasons.SeasonLabel(_model.Number(season.Id))).ToArray();
            if (empty.Length > 0)
                navigation.Children.Add(_owner.PreviewNotice(A("empty", ("count", empty.Length),
                    ("names", AppStrings.Language == "en" ? AdminTasksText.JoinList(empty)
                        : string.Join(AppStrings.FormatCulture.TextInfo.ListSeparator + " ", empty))), true));
            return navigation;
        }

        private FrameworkElement SeasonRow(ArrangedSeason season)
        {
            var name = _model.Label(season.Id);
            if (_renaming == season.Id) return RenameField(season, name);
            var row = new Grid { ColumnSpacing = 3, Padding = new Thickness(5, 4, 5, 4),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8) };
            _seasonCards[season.Id] = row;
            UpdateSeasonHighlight(row, season.Id == _model.Active);
            row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var poster = season.Poster?.PosterUrl ?? _model.ProviderSeason(_model.Number(season.Id))?.ProviderPosterUrl;
            row.Children.Add(SeasonChoice(season.Id, name, A("episodeCount", ("count", season.EpisodeKeys.Count)),
                _owner.FrameArtwork(poster, 32, 48)));
            var rename = Action(A("rename"), "arranger-rename-" + season.Id, () => BeginRename(season.Id), "pencil", iconOnly: true);
            Grid.SetColumn(rename, 1);
            row.Children.Add(rename);
            if (_model.Heir(season.Id) is { } heir)
            {
                var remove = Action(A("delete"), "arranger-delete-" + season.Id, () =>
                {
                    void Delete()
                    {
                        _model.Delete(season.Id);
                        Draw(SeasonId(_model.Active));
                    }
                    if (season.EpisodeKeys.Count == 0) Delete();
                    else _owner.Confirm(A("deleteTitle", ("season", name)),
                        A("deleteBody", ("count", season.EpisodeKeys.Count), ("heir", _model.Label(heir))),
                        A("deleteConfirm"), AppStrings.Get("common.cancel"), Delete, () => Focus("arranger-delete-" + season.Id));
                }, "trash-2", iconOnly: true);
                Grid.SetColumn(remove, 2);
                row.Children.Add(remove);
            }
            return row;
        }

        private RadioButton SeasonChoice(string id, string label, string meta, FrameworkElement? artwork = null)
        {
            var special = id == ArrangeSeasons.Specials;
            var selected = _model.Active == id;
            var choice = new RadioButton
            {
                GroupName = "arranger-season-navigation", IsChecked = selected, IsEnabled = !_busy,
                Content = ArtworkLine(artwork, 9, _owner.Text(label, 14, bold: true), _owner.Text(meta, 12, muted: true)),
                MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(5),
                BorderThickness = new Thickness(special ? 1 : 0), CornerRadius = new CornerRadius(8),
                BorderBrush = special && selected ? Tinted("AccentBrush", .45) : Tinted("BorderBrush", 0),
                Background = special && selected ? Tinted("AccentBrush", .12) : Tinted("SurfaceBrush", 0),
            };
            AutomationProperties.SetName(choice, label + " · " + meta);
            AutomationProperties.SetAutomationId(choice, SeasonId(id));
            _focusTargets[SeasonId(id)] = choice;
            choice.Checked += (_, _) =>
            {
                if (!_busy && choice.IsLoaded && ReferenceEquals(_focusTargets.GetValueOrDefault(SeasonId(id)), choice))
                    ActivateSeason(id);
            };
            choice.PreviewKeyDown += (_, args) =>
            {
                if (_busy || args.Key is not (VirtualKey.Up or VirtualKey.Down)) return;
                var available = _model.Seasons.Select(season => season.Id).Append(ArrangeSeasons.Specials)
                    .Select(season => _focusTargets.GetValueOrDefault(SeasonId(season)))
                    .OfType<RadioButton>().Where(radio => radio.IsLoaded && radio.IsEnabled).ToList();
                var index = available.IndexOf(choice);
                if (index < 0) return;
                args.Handled = true;
                var target = available[Math.Clamp(index + (args.Key == VirtualKey.Down ? 1 : -1), 0, available.Count - 1)];
                if (target.Focus(FocusState.Keyboard)) target.IsChecked = true;
            };
            return choice;
        }

        private void BeginRename(string id)
        {
            _renaming = id;
            Draw(RenameInputId);
        }

        private TextBox RenameField(ArrangedSeason season, string name)
        {
            var input = new TextBox
            {
                Text = season.Title,
                PlaceholderText = _model.ProviderSeason(_model.Number(season.Id))?.ProviderTitle is { Length: > 0 } title ? title : name,
                FontSize = 14 * _owner._textScale, MinWidth = 0, MaxLength = 500,
                IsEnabled = !_busy, HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetAutomationId(input, RenameInputId);
            AutomationProperties.SetName(input, A("rename"));
            _focusTargets[RenameInputId] = input;
            input.Tag = season.Id;
            input.PreviewKeyDown += (_, args) =>
            {
                if (HandleRenameKey(input, args.Key)) args.Handled = true;
            };
            input.LostFocus += (_, _) =>
            {
                // WinUI can deliver focus events after a row was replaced.
                // Give the current field a chance to retain focus before
                // committing on blur.
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (input.FocusState == FocusState.Unfocused)
                        FinishRename(input, cancel: false, restoreFocus: false);
                });
            };
            return input;
        }

        private bool HandleRenameKey(TextBox input, VirtualKey key)
        {
            if (key is not (VirtualKey.Escape or VirtualKey.Enter)) return false;
            FinishRename(input, cancel: key == VirtualKey.Escape, restoreFocus: true);
            return true;
        }

        private void FinishRename(TextBox input, bool cancel, bool restoreFocus)
        {
            if (input.Tag is not string id || _renaming != id
                || !ReferenceEquals(_focusTargets.GetValueOrDefault(RenameInputId), input)) return;
            _renaming = null;
            if (!cancel) _model.Rename(id, input.Text);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (IsLoaded && _renaming == null) Draw(restoreFocus ? "arranger-rename-" + id : null);
            });
        }

        private StackPanel Episodes()
        {
            var panel = new StackPanel { Spacing = 8 };
            _owner.Heading(panel, _model.Label(_model.Active), 20);
            var keys = _model.ActiveEpisodes;
            panel.Children.Add(_owner.Text(A("episodeCount", ("count", keys.Count)), 14, muted: true));
            if (keys.Count == 0)
            {
                _rows = null;
                var empty = _owner.Text(A("noEpisodes"), 14, muted: true);
                empty.TextAlignment = TextAlignment.Center;
                panel.Children.Add(new Border { Child = empty, BorderBrush = Brush("BorderBrush"), BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10), Padding = new Thickness(20, 26, 20, 26) });
            }
            else
            {
                var season = _model.Number(_model.Active);
                _rows = EpisodeRows(keys, index => ArrangeEpisodeRow(keys[index], season, index));
                AutomationProperties.SetAutomationId(_rows, "arranger-episodes");
                panel.Children.Add(_rows);
            }
            return panel;
        }

        private FrameworkElement ArrangeEpisodeRow(string key, int season, int index)
        {
            var episode = _model.Episode(key);
            var row = new Grid { ColumnSpacing = 6, RowSpacing = 3 };
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            var selected = new CheckBox { IsChecked = _model.Selected.Contains(key), IsEnabled = !_busy, Tag = key,
                MinWidth = 30, Padding = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(selected, A("select", ("title", episode.Title)));
            AutomationProperties.SetAutomationId(selected, "arranger-select-" + key);
            void Toggle(object sender, RoutedEventArgs args)
            {
                if (_busy || _syncing) return;
                var range = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
                _model.SetSelected(key, selected.IsChecked == true, range);
                UpdateSelection();
                _owner.RenderArrangementCommands();
            }
            selected.Checked += Toggle;
            selected.Unchecked += Toggle;
            row.Children.Add(selected);
            var detail = _owner.EpisodeSummary(new(episode, season, index + 1), Provider);
            Grid.SetColumn(detail, 1);
            row.Children.Add(detail);
            Button? split = null;
            if (season != 0 && index > 0)
            {
                split = Action(A("splitHere"), "arranger-split-" + key, () =>
                {
                    if (_model.SplitAt(key) is { } id) BeginRename(id);
                }, focusTarget: false);
                ToolTipService.SetToolTip(split, A("splitTitle"));
                AutomationProperties.SetName(split, A("splitTitle"));
                split.MaxWidth = 160;
                split.VerticalAlignment = VerticalAlignment.Center;
                if (_owner._narrow)
                {
                    row.RowDefinitions.Add(new() { Height = GridLength.Auto });
                    row.RowDefinitions.Add(new() { Height = GridLength.Auto });
                    Grid.SetColumn(split, 1);
                    Grid.SetRow(split, 1);
                }
                else
                {
                    row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                    Grid.SetColumn(split, 2);
                }
                row.Children.Add(split);
            }
            row.PreviewKeyDown += (_, args) =>
            {
                if (args.Key != VirtualKey.Tab || _busy || _rows is not { } list ||
                    row.XamlRoot is not { } root) return;
                var focused = FocusManager.GetFocusedElement(root);
                if (!ReferenceEquals(focused, selected) && !ReferenceEquals(focused, split)) return;
                var backward = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
                if (!backward && ReferenceEquals(focused, selected) && split != null)
                {
                    args.Handled = split.Focus(FocusState.Keyboard);
                    return;
                }
                if (backward && split != null && ReferenceEquals(focused, split))
                {
                    args.Handled = selected.Focus(FocusState.Keyboard);
                    return;
                }
                // StackLayout can virtualize the adjacent row before WinUI
                // searches for the next tab stop. Realize just that row.
                var adjacent = index + (backward ? -1 : 1);
                if (adjacent < 0 || adjacent >= _model.ActiveEpisodes.Count ||
                    list.GetOrCreateElement(adjacent) is not ContentControl { Content: Grid adjacentRow } holder) return;
                Control target = backward
                    ? adjacentRow.Children.OfType<Button>().LastOrDefault() ?? adjacentRow.Children.OfType<Control>().First()
                    : adjacentRow.Children.OfType<CheckBox>().First();
                holder.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                if (target.Focus(FocusState.Keyboard))
                {
                    args.Handled = true;
                    return;
                }
                if (!target.IsLoaded)
                {
                    args.Handled = true;
                    target.Loaded += FocusAdjacent;
                }
                void FocusAdjacent(object sender, RoutedEventArgs eventArgs)
                {
                    target.Loaded -= FocusAdjacent;
                    if (ReferenceEquals(_rows, list) && !_busy) target.Focus(FocusState.Keyboard);
                }
            };
            return row;
        }
    }
}
