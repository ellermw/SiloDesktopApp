using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using Windows.Foundation;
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
            foreach (var season in _model.Seasons)
                navigation.Children.Add(SeasonRow(season));

            navigation.Children.Add(Action(A("addSeason"), "arranger-add", () => BeginRename(_model.Add()), "plus"));
            var specials = SeasonCard(ArrangeSeasons.Specials);
            specials.Children.Add(SeasonChoice(ArrangeSeasons.Specials, _model.Label(ArrangeSeasons.Specials),
                A("specialsMeta", ("count", _model.Specials.Count))));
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
            var row = SeasonCard(season.Id);
            row.ColumnSpacing = 6;
            row.Padding = new Thickness(6);
            ((FrameworkElement)row.Children[0]).Margin = new Thickness(-6);
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(DragHandle(season.Id, name, season: true));
            if (_renaming == season.Id)
            {
                var input = RenameField(season, name);
                Grid.SetColumn(input, 1);
                row.Children.Add(input);
                return row;
            }
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var poster = season.Poster?.PosterUrl ?? _model.ProviderSeason(_model.Number(season.Id))?.ProviderPosterUrl;
            var choice = SeasonChoice(season.Id, name, A("episodeCount", ("count", season.EpisodeKeys.Count)),
                SeasonArtwork(poster));
            Grid.SetColumn(choice, 1);
            row.Children.Add(choice);
            var rename = Action(A("rename"), "arranger-rename-" + season.Id, () => BeginRename(season.Id), "pencil", iconOnly: true);
            Grid.SetColumn(rename, 2);
            row.Children.Add(rename);
            Button? remove = null;
            if (_model.Heir(season.Id) is { } heir)
            {
                remove = Action(A("delete"), "arranger-delete-" + season.Id, () =>
                {
                    void Delete()
                    {
                        _model.Delete(season.Id);
                        Draw(SeasonId(_model.Active));
                    }
                    if (season.EpisodeKeys.Count == 0) Delete();
                    else _owner.Confirm(A("deleteTitle", ("season", _model.Label(season.Id))),
                        A("deleteBody", ("count", season.EpisodeKeys.Count), ("heir", _model.Label(heir))),
                        A("deleteConfirm"), AppStrings.Get("common.cancel"), Delete, () => Focus("arranger-delete-" + season.Id));
                }, "trash-2", iconOnly: true);
                Grid.SetColumn(remove, 3);
                row.Children.Add(remove);
            }
            TrackRowActions(row, rename, remove);
            return row;
        }

        private Grid SeasonCard(string id)
        {
            var row = new Grid { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8) };
            var outline = new Microsoft.UI.Xaml.Shapes.Rectangle
            {
                StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 4, 3 }, RadiusX = 7, RadiusY = 7,
                IsHitTestVisible = false, Visibility = Visibility.Collapsed,
            };
            AutomationProperties.SetAutomationId(outline, "arranger-drop-outline");
            Grid.SetColumnSpan(outline, 4);
            row.Children.Add(outline);
            AutomationProperties.SetAutomationId(row, "arranger-season-row-" + id);
            _seasonCards[id] = row;
            SetPointerSizing(row, _ => PaintSeasonCard(id, row));
            void ShowHover(object sender, PointerRoutedEventArgs args)
            {
                if (args.Pointer.PointerDeviceType == PointerDeviceType.Touch || ReferenceEquals(_hoveredSeason, row)) return;
                _hoveredSeason = row;
                PaintSeasonCard(id, row);
            }
            row.PointerEntered += ShowHover;
            row.AddHandler(PointerMovedEvent, new PointerEventHandler(ShowHover), true);
            row.PointerExited += (_, _) =>
            {
                if (ReferenceEquals(_hoveredSeason, row)) _hoveredSeason = null;
                PaintSeasonCard(id, row);
            };
            return row;
        }

        private void PaintSeasonCard(string id, Grid row)
        {
            var active = _model.Active == id;
            var dropping = !active && _drag is { Started: true, Season: false };
            var over = dropping && ReferenceEquals(_drag?.Target?.Row, row);
            row.BorderBrush = Tinted("PrimaryTextBrush", over ? 1 : active && !dropping ? .30 : 0);
            row.Background = over || active ? Tinted("PrimaryTextBrush", over ? .15 : .10)
                : Tinted("SurfaceRaisedBrush", !_owner._coarsePointer && ReferenceEquals(_hoveredSeason, row) ? .50 : 0);
            row.Opacity = _drag is { Started: true, Season: true } drag && drag.Key == id ? .60 : 1;
            var outline = (Microsoft.UI.Xaml.Shapes.Rectangle)row.Children[0];
            outline.Stroke = Brush("BorderBrush");
            outline.Visibility = dropping && !over ? Visibility.Visible : Visibility.Collapsed;
        }

        private RadioButton SeasonChoice(string id, string label, string meta, FrameworkElement? artwork = null)
        {
            var special = id == ArrangeSeasons.Specials;
            var choice = new RadioButton
            {
                GroupName = "arranger-season-navigation" + _owner._radioScope, IsChecked = _model.Active == id, IsEnabled = !_busy,
                Template = _owner.PlainRadio, UseSystemFocusVisuals = true,
                MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center,
                Padding = special ? new Thickness(12, 8, 12, 8) : new Thickness(0),
                BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(8),
                Background = Tinted("PrimaryTextBrush", 0),
            };
            SetSeasonChoiceContent(choice, label, meta, artwork);
            AutomationProperties.SetAutomationId(choice, SeasonId(id));
            _focusTargets[SeasonId(id)] = choice;
            choice.Checked += (_, _) =>
            {
                if (!_busy && choice.IsLoaded && ReferenceEquals(_focusTargets.GetValueOrDefault(SeasonId(id)), choice))
                    ActivateSeason(id);
            };
            choice.PreviewKeyDown += (_, args) =>
            {
                if (_busy) return;
                if (args.Key is VirtualKey.Space or VirtualKey.Enter)
                {
                    args.Handled = true;
                    choice.IsChecked = true;
                    return;
                }
                if (args.Key is not (VirtualKey.Up or VirtualKey.Down)) return;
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

        private Border SeasonArtwork(string? poster)
        {
            var art = _owner.FrameArtwork(poster, 32, 48);
            art.BorderThickness = new Thickness(1);
            art.BorderBrush = Tinted("BorderBrush", .60);
            art.Background = Brush("SurfaceBrush");
            return art;
        }

        private void SetSeasonChoiceContent(RadioButton choice, string label, string meta, FrameworkElement? artwork)
        {
            var title = _owner.Text(label, 14);
            title.FontWeight = Microsoft.UI.Text.FontWeights.Medium;
            choice.Content = ArtworkLine(artwork, 10, title, _owner.Text(meta, 12, muted: true));
            AutomationProperties.SetName(choice, label + " · " + meta);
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
            _episodeHeading = _owner.Heading(panel, _model.Label(_model.Active), 20);
            var keys = _model.ActiveEpisodes;
            panel.Children.Add(_owner.Text(A("episodeCount", ("count", keys.Count)), 14, muted: true));
            _details = _model.Season(_model.Active) is { } detailsSeason ? new SeasonDetails(this, detailsSeason) : null;
            if (_details != null) panel.Children.Add(_details.View);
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
                var list = new Grid();
                list.Children.Add(new Border { CornerRadius = new CornerRadius(16), Background = Brush("SurfaceBrush"),
                    BorderThickness = new Thickness(1), BorderBrush = Tinted("BorderBrush", .72), IsHitTestVisible = false });
                // A separate surface avoids clipping the row fills through
                // the list's rounded border in the WinUI compositor.
                _rows.Margin = new Thickness(1);
                list.Children.Add(_rows);
                panel.Children.Add(list);
            }
            return panel;
        }

        private FrameworkElement ArrangeEpisodeRow(string key, int season, int index)
        {
            var episode = _model.Episode(key);
            var row = new Grid { ColumnSpacing = 12, Tag = key, MinHeight = 60, Padding = new Thickness(12, 8, 12, 8) };
            var first = index == 0 ? 15 : 0;
            var last = index == _model.ActiveEpisodes.Count - 1 ? 15 : 0;
            row.CornerRadius = new CornerRadius(first, first, last, last);
            AutomationProperties.SetAutomationId(row, "arranger-episode-row-" + key);
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            var divider = new Microsoft.UI.Xaml.Shapes.Rectangle { Height = 1, VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(-12, 0, -12, -8), Fill = Tinted("BorderBrush", .40), IsHitTestVisible = false };
            AutomationProperties.SetAutomationId(divider, "arranger-episode-divider");
            Grid.SetColumnSpan(divider, row.ColumnDefinitions.Count);
            row.Children.Add(divider);
            var selected = new CheckBox { IsChecked = _model.Selected.Contains(key), IsEnabled = !_busy, Tag = key,
                Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
            SetPointerSizing(selected, coarse => selected.MinWidth = selected.MinHeight = coarse ? 44 : 20);
            var episodeName = EpisodeLabels.Name(episode.ProviderEpisode, episode.Title);
            AutomationProperties.SetName(selected, A("select", ("title", episodeName)));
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
            PaintEpisodeSelection(row, selected.IsChecked == true);
            var grip = DragHandle(key, episodeName, season: false);
            Grid.SetColumn(grip, 1);
            row.Children.Add(grip);
            var detail = _owner.EpisodeSummary(new(episode, season, index + 1), Provider, arranged: true);
            Grid.SetColumn(detail, 2);
            row.Children.Add(detail);
            Button? split = null;
            if (season != 0 && index > 0)
            {
                split = SplitChip(key);
                var overlay = new EndOverlay();
                overlay.Children.Add(split);
                Grid.SetColumnSpan(overlay, row.ColumnDefinitions.Count);
                row.Children.Add(overlay);
                TrackRowActions(row, split);
                var chip = split.Content;
                var scissors = WebUiIcon.Create("scissors", 16, Brush("SecondaryTextBrush"));
                var shadow = split.Shadow;
                SetPointerSizing(split, coarse =>
                {
                    detail.Margin = new Thickness(0, 0, coarse ? 56 : 0, 0);
                    split.Content = coarse ? scissors : chip;
                    split.Style = (Style)Application.Current.Resources[coarse ? "GhostButtonStyle" : "SecondaryButtonStyle"];
                    split.Padding = coarse ? new Thickness(0) : new Thickness(8, 4, 8, 4);
                    split.Width = coarse ? 44 : double.NaN;
                    split.MinWidth = split.MinHeight = coarse ? 44 : 0;
                    split.BorderThickness = new Thickness(coarse ? 0 : 1);
                    split.Background = coarse ? Tinted("PrimaryTextBrush", 0) : Brush("SurfaceBrush");
                    split.Shadow = coarse ? null : shadow;
                    split.Translation = new System.Numerics.Vector3(0, 0, coarse ? 0 : 4);
                });
            }
            row.PreviewKeyDown += (_, args) =>
            {
                if (args.Key != VirtualKey.Tab || _busy || _rows is not { } list ||
                    row.XamlRoot is not { } root) return;
                var focused = FocusManager.GetFocusedElement(root);
                if (!ReferenceEquals(focused, selected) && !ReferenceEquals(focused, grip) && !ReferenceEquals(focused, split)) return;
                var backward = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
                Control? neighbor = backward
                    ? ReferenceEquals(focused, split) ? grip : ReferenceEquals(focused, grip) ? selected : null
                    : ReferenceEquals(focused, selected) ? grip : ReferenceEquals(focused, grip) ? split : null;
                if (neighbor != null)
                {
                    args.Handled = neighbor.Focus(FocusState.Keyboard);
                    return;
                }
                // StackLayout can virtualize the adjacent row before WinUI
                // searches for the next tab stop. Realize just that row.
                var adjacent = index + (backward ? -1 : 1);
                if (adjacent < 0 || adjacent >= _model.ActiveEpisodes.Count ||
                    list.GetOrCreateElement(adjacent) is not ContentControl { Content: Grid adjacentRow } holder) return;
                Control target = backward
                    ? EditorDialogPresentation.Descendants<Button>(adjacentRow).LastOrDefault() ?? adjacentRow.Children.OfType<Control>().First()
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

        private Button SplitChip(string key)
        {
            var split = Action(A("splitTitle"), "arranger-split-" + key, () =>
            {
                if (_model.SplitAt(key) is { } id) BeginRename(id);
            }, focusTarget: false);
            split.Style = (Style)Application.Current.Resources["SecondaryButtonStyle"];
            split.Background = Brush("SurfaceBrush");
            split.BorderBrush = Brush("BorderBrush");
            split.BorderThickness = new Thickness(1);
            split.CornerRadius = new CornerRadius(6);
            split.Padding = new Thickness(8, 4, 8, 4);
            split.MinWidth = split.MinHeight = 0;
            split.Shadow = new ThemeShadow();
            split.Translation = new System.Numerics.Vector3(0, 0, 4);
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            content.Children.Add(WebUiIcon.Create("scissors", 14, Brush("SecondaryTextBrush")));
            content.Children.Add(_owner.Text(A("splitHere"), 12, muted: true));
            split.Content = content;
            ToolTipService.SetToolTip(split, A("splitTitle"));
            return split;
        }

        private void PaintEpisodeSelection(Grid row, bool selected)
        {
            row.Background = ReferenceEquals(_drag?.Target?.Row, row) ? EpisodeRowTint(.15) :
                selected ? EpisodeRowTint(.08) : Tinted("PrimaryTextBrush", 0);
            row.Opacity = _drag is { Started: true, Season: false } drag && Equals(row.Tag, drag.Key) ? 0 : 1;
        }

        private static SolidColorBrush EpisodeRowTint(double strength)
        {
            var surface = ((SolidColorBrush)Brush("SurfaceBrush")).Color;
            var primary = ((SolidColorBrush)Brush("PrimaryTextBrush")).Color;
            return new SolidColorBrush(Windows.UI.Color.FromArgb(255,
                Mix(surface.R, primary.R), Mix(surface.G, primary.G), Mix(surface.B, primary.B)));

            byte Mix(byte background, byte foreground) =>
                (byte)Math.Round(background + (foreground - background) * strength);
        }

        private void TrackRowActions(Grid row, params Button?[] actions)
        {
            var hovered = false;
            void Update(DependencyObject? focus)
            {
                var revealed = _owner._coarsePointer || hovered || IsWithin(row, focus);
                foreach (var action in actions)
                {
                    if (action == null) continue;
                    action.Opacity = revealed ? 1 : 0;
                    action.IsHitTestVisible = revealed;
                }
            }
            DependencyObject? KeyboardFocus() => row.XamlRoot is { } root &&
                FocusManager.GetFocusedElement(root) is Control { FocusState: FocusState.Keyboard } focused ? focused : null;
            void ShowHover(object sender, PointerRoutedEventArgs args)
            {
                var fine = args.Pointer.PointerDeviceType != PointerDeviceType.Touch;
                if (hovered == fine) return;
                hovered = fine;
                Update(KeyboardFocus());
            }
            row.PointerEntered += ShowHover;
            row.AddHandler(PointerMovedEvent, new PointerEventHandler(ShowHover), true);
            row.PointerExited += (_, _) => { hovered = false; Update(KeyboardFocus()); };
            row.GettingFocus += (_, args) => Update(args.FocusState == FocusState.Keyboard ? args.NewFocusedElement : null);
            row.LosingFocus += (_, args) => Update(args.FocusState == FocusState.Keyboard ? args.NewFocusedElement : null);
            SetPointerSizing(row, coarse =>
            {
                if (coarse) hovered = false;
                Update(KeyboardFocus());
            });

            static bool IsWithin(Grid row, DependencyObject? focus)
            {
                for (var element = focus; element != null; element = VisualTreeHelper.GetParent(element))
                    if (ReferenceEquals(row, element)) return true;
                return false;
            }
        }

        // A fine-pointer chip is overlaid without contributing to the row's desired size.
        private sealed class EndOverlay : Panel
        {
            protected override Size MeasureOverride(Size availableSize)
            {
                foreach (var child in Children) child.Measure(availableSize);
                return new Size(0, 0);
            }

            protected override Size ArrangeOverride(Size finalSize)
            {
                foreach (var child in Children)
                {
                    var width = Math.Min(finalSize.Width, child.DesiredSize.Width);
                    var height = Math.Min(finalSize.Height, child.DesiredSize.Height);
                    child.Arrange(new Rect(Math.Max(0, finalSize.Width - width), (finalSize.Height - height) / 2, width, height));
                }
                return finalSize;
            }
        }
    }
}
