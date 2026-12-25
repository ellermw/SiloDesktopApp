using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using Windows.Foundation;
using Windows.System;

internal static partial class EpisodeOrderDialogNativeFixture
{
    private static async Task RunSeasonDragAsync(Grid root, Window window, SettingsService settings, Wire wire,
        Func<bool, Task<ContentDialog>> open)
    {
        var style = settings.Load();
        style.UiTextScale = "default";
        settings.Save(style);
        wire.SeedDragArrangement();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        var writes = wire.CustomWrites;
        var hasCursor = DragGetCursorPos(out var previous);
        Check(hasCursor, "Could not preserve the pointer before the drag fixture.");
        var mouseDown = false;
        var touchReady = false;
        var pointerTrace = new Queue<string>();
        var presenter = window.AppWindow.Presenter as Microsoft.UI.Windowing.OverlappedPresenter;
        var wasTopmost = presenter?.IsAlwaysOnTop == true;
        try
        {
            if (presenter != null) presenter.IsAlwaysOnTop = true;
            window.AppWindow.Move(new Windows.Graphics.PointInt32(8, 8));
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1240, 830));
            window.Activate();
            await Until(() => root.XamlRoot.Size.Width >= 1100, "wide visible fixture",
                () => $"client={window.AppWindow.ClientSize}; XAML={root.XamlRoot.Size}");
            var dialog = await open(false);
            await Wait(() => Season("Season 1 · Prologue") != null && Season("Season 2 · Bridge") != null
                && VisibleText(dialog, "Drag to reorder · drop episodes here"), "stored reorderable seasons and season hint");
            if (!DragOwnsWindow(DragGetForegroundWindow()))
            {
                // Windows can deny a foreground request from a background
                // process. Clicking our title activates only this fixture.
                MovePointer(VisiblePart<Grid>(dialog, "episode-order-header"));
                Check(CursorOwned(), "The cursor left the fixture before activation.");
                mouseDown = true;
                DragMouseEvent(2, 0, 0, 0, 0);
                Release();
                await Until(() => DragOwnsWindow(DragGetForegroundWindow()), "owned dialog receives pointer activation",
                    () => $"foreground owned={DragOwnsWindow(DragGetForegroundWindow())}, cursor owned={CursorOwned()}");
            }
            var prologue = KeyFor(Season("Season 1 · Prologue")!);
            var bridge = KeyFor(Season("Season 2 · Bridge")!);
            await ReseatContentAsync(dialog, SeasonRow(prologue));
            await VerifySeasonInputModesAsync(prologue, "wide");
            var seasonGrip = Grip("season", prologue);
            Check(AutomationProperties.GetName(seasonGrip) == "Drag Season 1 · Prologue", "Season handle lacks its accessible name.");

            await BeginAsync(seasonGrip);
            MovePointer(SeasonRow(bridge));
            await Until(() => Highlighted(SeasonRow(bridge)), "real season drag highlights the other season", () =>
                $"background opacity={RowBackground(SeasonRow(bridge))?.Opacity:R}; pointer=[{string.Join(" | ", pointerTrace)}]");
            Check(Math.Abs(SeasonRow(prologue).Opacity - .60) < .005, "The dragged season should be at 60% opacity.");
            await CaptureDialogAsync(dialog, "arranger-drag-season-hover");
            Release();
            await Wait(() => Season("Season 1 · Bridge") != null && Season("Season 2 · Prologue") is { IsChecked: true }
                && NameOfGrip("season", prologue) == "Drag Season 2 · Prologue",
                "season drop swaps numbering while keeping the authored season selected");
            await CaptureDialogAsync(dialog, "arranger-drag-season-reordered");

            var scroller = VisiblePart<ScrollViewer>(dialog, "episode-order-episode-scroll")!;
            await ScrollToEndAsync(scroller, "three episode rows under details");
            await VerifyInputModesAsync("second", "wide", scroller);
            var singleDigitNumber = NumberWidth("pilot");
            Check(Math.Abs(singleDigitNumber - 32) < 1, $"The single-digit column was {singleDigitNumber} DIP.");
            var pilot = Grip("episode", "pilot");
            Check(AutomationProperties.GetName(pilot) == "Drag Pilot", "Episode handle lacks its accessible name.");
            await BeginAsync(pilot);
            MovePointer(EpisodeRow("second"));
            await Wait(() => PreviewText("Pilot") && Highlighted(EpisodeRow("second")), "episode preview reaches the adjacent row");
            var previewOrigin = Bounds(VisiblePart<Border>(dialog, "arranger-drag-preview")!, root);
            MovePointer(EpisodeRow("other"));
            await Wait(() => PreviewText("Pilot") && Highlighted(EpisodeRow("other")) &&
                Math.Abs(Bounds(VisiblePart<Border>(dialog, "arranger-drag-preview")!, root).Y - previewOrigin.Y) > 4,
                "single episode preview follows the pointer and highlights its reorder target");
            await CaptureDialogAsync(dialog, "arranger-drag-episode-hover");
            Release();
            await Wait(() => Order("second", "other", "pilot") && !AnyPreview(), "native episode drop reorders within the active season");
            await CaptureDialogAsync(dialog, "arranger-drag-episode-reordered");

            // Keyboard sorting uses the same handles and keeps the existing keyboard move control available.
            var keyboardGrip = Grip("episode", "pilot");
            await ArrangerKeyAsync(keyboardGrip, VirtualKey.Space, handled: () => PreviewText("Pilot"));
            await ArrangerKeyAsync(keyboardGrip, VirtualKey.Up, handled: () => Highlighted(EpisodeRow("other")));
            await ArrangerKeyAsync(keyboardGrip, VirtualKey.Space, handled: () => !AnyPreview());
            await Wait(() => Order("second", "pilot", "other"), "keyboard handle reorders one position up");

            await ArrangerKeyAsync(SelectEpisode("second"), VirtualKey.Space);
            await ArrangerKeyAsync(SelectEpisode("pilot"), VirtualKey.Space);
            await Wait(() => VisibleText(dialog, "2 selected") && VisibleText(dialog, "Tip: drag a selected row onto a season")
                && VisiblePart<ComboBox>(dialog, "arranger-move-to") != null, "selection hint and existing Move to command");
            await RevealAsync(Grip("episode", "second"), VisiblePart<ScrollViewer>(dialog, "episode-order-episode-scroll")!);
            var selectedGrip = Grip("episode", "second");
            await BeginAsync(selectedGrip);
            MovePointer(SeasonRow(bridge));
            await Wait(() => PreviewText("2 episodes") && Highlighted(SeasonRow(bridge)), "real drag of two selected episodes targets a season");
            CheckSeasonDropState(SeasonRow(bridge), SeasonRow(prologue), SeasonRow(ArrangeSeasons.Specials));
            await CaptureDialogAsync(dialog, "arranger-drag-selected-preview");
            await ArrangerKeyAsync(selectedGrip, VirtualKey.Escape, handled: () => !AnyPreview());
            await Wait(() => !AnyPreview() && PopupDialog(root) == dialog && VisibleText(dialog, "2 selected")
                && !Highlighted(SeasonRow(bridge)), "Escape cancels only the live drag");
            Check(Outline(SeasonRow(prologue)).Visibility == Visibility.Collapsed &&
                EpisodeTint(EpisodeRow("second"), .08),
                "Escape did not restore the selected episode appearance or clear the dashed borders.");
            Release();
            await Wait(() => Order("second", "pilot", "other") && wire.CustomWrites == writes && dialog.PrimaryButtonText == "Save seasons",
                "releasing after Escape keeps episode order and the editor open");
            await CaptureDialogAsync(dialog, "arranger-drag-cancelled");

            await RevealAsync(Grip("episode", "second"), VisiblePart<ScrollViewer>(dialog, "episode-order-episode-scroll")!);
            await BeginAsync(Grip("episode", "second"));
            MovePointer(SeasonRow(bridge));
            await Wait(() => PreviewText("2 episodes") && Highlighted(SeasonRow(bridge)), "second real drag has the same multi-episode payload");
            Release();
            await Wait(() => HasText(dialog, "Moved 2 episodes to Season 1 · Bridge") && !AnyPreview()
                && !VisibleText(dialog, "2 selected") && Season("Season 1 · Bridge")?.IsChecked == false,
                "cross-season drop moves the selected episodes without switching the active season");
            await CaptureDialogAsync(dialog, "arranger-drag-selected-moved");
            await SelectSeasonAsync("Season 1 · Bridge");
            await ScrollToEndAsync(VisiblePart<ScrollViewer>(dialog, "episode-order-episode-scroll")!, "bridge episode rows");
            await Wait(() => Order("target", "second", "pilot"), "destination appends the selection in source order");
            await CaptureDialogAsync(dialog, "arranger-drag-destination-order");

            await SelectSeasonAsync("Season 2 · Prologue");
            await RevealAsync(Grip("episode", "other"), VisiblePart<ScrollViewer>(dialog, "episode-order-episode-scroll")!);
            await BeginAsync(Grip("episode", "other"));
            MovePointer(Season("Specials")!);
            await Wait(() => PreviewText("The Chasm") && Highlighted(SeasonRow(ArrangeSeasons.Specials)), "Specials is a live drop target");
            CheckSeasonDropState(SeasonRow(ArrangeSeasons.Specials), SeasonRow(prologue), SeasonRow(bridge));
            await CaptureDialogAsync(dialog, "arranger-drag-specials-hover");
            Release();
            await Wait(() => HasText(dialog, "Moved 1 episode to Specials") && HasText(dialog, "No episodes yet."),
                "single episode crosses to Specials");
            await SelectSeasonAsync("Specials");
            await Wait(() => Order("behind", "other"), "Specials contains its original and dropped episodes");
            await CaptureDialogAsync(dialog, "arranger-drag-specials-moved");

            await SelectSeasonAsync("Season 3 · Archive");
            CheckWideChrome(dialog, "long drag-ready season", expectArrangement: true);
            await VerifyLongListAsync(VisiblePart<ScrollViewer>(dialog, "episode-order-episode-scroll")!, "wide");
            Check(Math.Abs(NumberWidth("long-520") - singleDigitNumber) < 1 &&
                Math.Abs(NumberWidth("long-519") - singleDigitNumber) < 1, "The three-digit position column does not match one digit.");
            Check(Math.Abs(Bounds(Find<TextBlock>(EpisodeRow("long-519")!, "episode-order-position")!, root).X
                - Bounds(Find<TextBlock>(EpisodeRow("long-520")!, "episode-order-position")!, root).X) < 1,
                "The three-digit position columns do not line up.");

            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(460, 740));
            await Wait(() => root.XamlRoot.Size.Width < 500 && VisiblePart<ScrollViewer>(dialog, "episode-order-body-scroll") != null,
                "narrow arranger uses its single scroll column");
            var outer = VisiblePart<ScrollViewer>(dialog, "episode-order-body-scroll")!;
            // The redraw returns focus to the active season in a later callback and scrolls to it, which
            // would move the row under test away from the pointer.
            await Wait(() => Season("Season 3 · Archive") is { } active
                && ReferenceEquals(FocusManager.GetFocusedElement(dialog.XamlRoot), active), "narrow redraw returns focus to the active season");
            await DrainInputAsync(dialog.DispatcherQueue);
            await RevealAsync(Grip("season", bridge), outer);
            await VerifySeasonInputModesAsync(bridge, "narrow");
            await TapHeaderAsync(dialog);
            await Wait(() => Grip("season", bridge).ActualHeight >= 44 &&
                VisiblePart<Button>(dialog, "arranger-rename-" + bridge)?.Opacity == 1, "touch reveals narrow season actions");
            foreach (var id in new[] { "arranger-drag-season-" + bridge, "arranger-rename-" + bridge, "arranger-delete-" + bridge })
                CheckTouchSize(VisiblePart<Button>(dialog, id)!, id);
            await CaptureDialogAsync(dialog, "arranger-drag-touch-seasons");
            await VerifyLongListAsync(outer, "narrow");
            await VerifyInputModesAsync("long-520", "narrow", outer);
            await TapHeaderAsync(dialog);
            await Wait(() => Grip("episode", "long-520").ActualHeight >= 44, "touch keeps narrow episode actions visible");
            foreach (var id in new[] { "arranger-drag-episode-long-520", "arranger-split-long-520" })
                CheckTouchSize(VisiblePart<Button>(dialog, id)!, id);
            CheckTouchSize(SelectEpisode("long-520"), "archive checkbox");
            await CaptureDialogAsync(dialog, "arranger-drag-touch-episodes");

            Check(wire.CustomWrites == writes, "Drag changed the server before Save seasons.");
            await ArrangerKeyAsync(Primary(dialog), VirtualKey.Space);
            await Wait(() => wire.CustomWrites == writes + 1 && PopupDialog(root) == null, "dragged arrangement publishes on save");
            var saved = wire.LastArrangement?.Seasons;
            Check(saved is { Count: 4 } && saved[0].Title == "Bridge"
                && saved[0].Episodes.SequenceEqual(["target", "second", "pilot"])
                && saved[1] is { Title: "Prologue", Overview: "Authored notes", Poster.Source: "stored.jpg" }
                && saved[1].Episodes.Count == 0 && saved[2].Episodes.Count == 520
                && saved[3].Episodes.SequenceEqual(["behind", "other"]),
                "The saved arrangement lost drag order, authored season details, or Specials.");

            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1240, 830));
            style.UiTextScale = "x-large";
            settings.Save(style);
            await Until(() => root.XamlRoot.Size.Width >= 1100, "Extra Large drag dialog uses a wide host");
            dialog = await open(false);
            await Wait(() => Season("Season 1 · Bridge")?.IsChecked == true &&
                VisiblePart<ScrollViewer>(dialog, "episode-order-episode-scroll") is { ViewportHeight: > 0 }, "Extra Large stored order is laid out");
            await VerifySeasonInputModesAsync(KeyFor(Season("Season 1 · Bridge")!), "extra-large");
            var extraScroll = VisiblePart<ScrollViewer>(dialog, "episode-order-episode-scroll")!;
            await ScrollToEndAsync(extraScroll, "Extra Large episode actions");
            await VerifyInputModesAsync("pilot", "extra-large", extraScroll);
            await ArrangerKeyAsync(Command(dialog, "CloseButton"), VirtualKey.Space);
            await Wait(() => PopupDialog(root) == null, "Extra Large row inspection closes without writes");
            Program.Log("PASS: actual pointer season and episode reordering, multi-selection, Specials, Escape, keyboard grip, virtualization and 44px touch targets.");

            Task Wait(Func<bool> ready, string expected) => Until(ready, expected, () =>
                $"dialog={PopupDialog(root) == dialog}, primary={dialog.PrimaryButtonText}, preview={AnyPreview()}, " +
                $"seasons=[{string.Join(", ", Desc<RadioButton>(dialog).Where(radio => AutomationProperties.GetAutomationId(radio)
                    .StartsWith("arranger-season-", StringComparison.Ordinal)).Select(AutomationProperties.GetName))}], " +
                $"rows=[{string.Join(", ", Realized().Take(20).Select(row => row.Tag))}], writes={wire.CustomWrites}; " +
                $"pointer=[{string.Join(" | ", pointerTrace)}]");
            RadioButton? Season(string label) => Desc<RadioButton>(dialog).FirstOrDefault(radio =>
                radio.IsLoaded && AutomationProperties.GetAutomationId(radio).StartsWith("arranger-season-", StringComparison.Ordinal)
                && AutomationProperties.GetName(radio).StartsWith(label + " · ", StringComparison.Ordinal));
            static string KeyFor(RadioButton season) => AutomationProperties.GetAutomationId(season)["arranger-season-".Length..];
            Button Grip(string kind, string key) => VisiblePart<Button>(dialog, "arranger-drag-" + kind + "-" + key)
                ?? throw new InvalidOperationException("Missing grip " + kind + " " + key);
            Grid SeasonRow(string key) => VisiblePart<Grid>(dialog, "arranger-season-row-" + key)!;
            Grid? EpisodeRow(string key) => VisiblePart<Grid>(dialog, "arranger-episode-row-" + key);
            CheckBox SelectEpisode(string key) => VisiblePart<CheckBox>(dialog, "arranger-select-" + key)!;
            string NameOfGrip(string kind, string key) => AutomationProperties.GetName(Grip(kind, key));
            bool AnyPreview() => VisiblePart<Border>(dialog, "arranger-drag-preview") != null;
            bool PreviewText(string label) => VisiblePart<Border>(dialog, "arranger-drag-preview") is { } preview && HasText(preview, label);
            bool Highlighted(FrameworkElement? row) => row?.Tag is string ? EpisodeTint(row, .15)
                : RowBackground(row) is SolidColorBrush brush && Math.Abs(brush.Opacity - .15) < .005;
            bool EpisodeTint(FrameworkElement? row, double strength)
            {
                if (RowBackground(row) is not SolidColorBrush { Opacity: 1 } brush || brush.Color.A != 255) return false;
                var surface = ((SolidColorBrush)Application.Current.Resources["SurfaceBrush"]).Color;
                var primary = ((SolidColorBrush)Application.Current.Resources["PrimaryTextBrush"]).Color;
                return Close(surface.R, primary.R, brush.Color.R) && Close(surface.G, primary.G, brush.Color.G)
                    && Close(surface.B, primary.B, brush.Color.B);

                bool Close(byte background, byte foreground, byte actual) =>
                    Math.Abs(background + (foreground - background) * strength - actual) <= 1;
            }
            Brush? RowBackground(FrameworkElement? row) => row switch { Grid grid => grid.Background, Control control => control.Background, _ => null };
            double NumberWidth(string key)
            {
                var position = Find<TextBlock>(EpisodeRow(key)!, "episode-order-position")!;
                return ((Grid)position.Parent).ColumnDefinitions[Grid.GetColumn(position)].ActualWidth;
            }
            Microsoft.UI.Xaml.Shapes.Rectangle Outline(Grid row) =>
                Find<Microsoft.UI.Xaml.Shapes.Rectangle>(row, "arranger-drop-outline")!;
            void CheckSeasonDropState(Grid target, Grid active, params Grid[] others)
            {
                Check(target.BorderBrush is SolidColorBrush { Opacity: 1 } && Highlighted(target)
                    && Outline(target).Visibility == Visibility.Collapsed && Outline(active).Visibility == Visibility.Collapsed && others.All(row =>
                        Outline(row) is { Visibility: Visibility.Visible, StrokeDashArray.Count: > 0 }),
                    "Episode drop targets need a dashed outline, a solid primary border under the pointer, and no outline on the active source.");
            }
            IEnumerable<Grid> Realized() => Desc<Grid>(VisiblePart<ItemsRepeater>(dialog, "arranger-episodes"))
                .Where(row => row.Tag is string && row.IsLoaded);
            bool Order(params string[] keys)
            {
                var positions = keys.Select(key => EpisodeRow(key)).ToArray();
                return positions.All(row => row != null) && positions.Select(row => Bounds(row!, root).Y)
                    .Zip(positions.Skip(1).Select(row => Bounds(row!, root).Y), (a, b) => a < b).All(inOrder => inOrder);
            }

            async Task SelectSeasonAsync(string label)
            {
                await Wait(() => Season(label) is { IsEnabled: true, ActualWidth: > 0 }, "season available " + label);
                var radio = Season(label)!;
                await ArrangerKeyAsync(radio, VirtualKey.Space, handled: () => radio.IsChecked == true);
                await Wait(() => radio.IsChecked == true, "season selected " + label);
            }

            async Task RevealAsync(FrameworkElement child, ScrollViewer scroll)
            {
                await Wait(() =>
                {
                    var bounds = Bounds(child, scroll);
                    if (bounds.Top >= 0 && bounds.Bottom <= scroll.ActualHeight + 1) return true;
                    child.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = .5 });
                    return false;
                }, "row action appears inside the scrolling viewport");
            }

            async Task VerifyLongListAsync(ScrollViewer scroll, string size)
            {
                await Wait(() => scroll.ScrollableHeight > 1000, size + " 520-episode season has its full scroll range");
                var max = 0;
                foreach (var fraction in new[] { .15, .43, .75, 1.0 })
                {
                    await Wait(() =>
                    {
                        max = Math.Max(max, Realized().Count());
                        var target = scroll.ScrollableHeight * fraction;
                        var arrived = fraction == 1 ? EpisodeRow("long-520") != null && Math.Abs(scroll.VerticalOffset - target) <= 2
                            : Math.Abs(scroll.VerticalOffset - target) <= scroll.ViewportHeight;
                        if (!arrived) scroll.ChangeView(null, target, null, disableAnimation: true);
                        return arrived;
                    }, $"{size} virtualized list scroll {fraction:P0}");
                }
                Check(max is > 0 and < 64, $"{size}: realized {max} episode rows for a 520-episode season.");
                Program.Log($"INFO: {size} 520-episode season realized at most {max} rows during the scroll checks.");
                await CaptureDialogAsync(dialog, "arranger-drag-long-" + size + "-tail");
            }

            async Task VerifyInputModesAsync(string key, string size, ScrollViewer scroll)
            {
                await Wait(() => EpisodeRow(key) != null, size + " split row is realized");
                var row = EpisodeRow(key)!;
                var split = Find<Button>(row, "arranger-split-" + key)!;
                var header = VisiblePart<Grid>(dialog, "episode-order-header")!;
                var footer = Primary(dialog).IsEnabled ? Primary(dialog) : Command(dialog, "CloseButton");
                await RevealAsync(row, scroll);
                await ArrangerFocusAsync(footer);
                MovePointer(row);
                await Wait(() => split.Content is StackPanel && split.Opacity == 1 && split.IsHitTestVisible,
                    size + " mouse hover reveals the scissors-and-text chip");
                var height = row.ActualHeight;
                await CaptureDialogAsync(dialog, "arranger-drag-rows-hover-" + size);
                MovePointer(header);
                await Wait(() => split.Opacity == 0 && !split.IsHitTestVisible, size + " moving away hides the chip");
                await ArrangerFocusAsync(split);
                await Wait(() => split.Opacity == 1 && split.IsHitTestVisible, size + " native keyboard focus reveals the chip");
                await CaptureDialogAsync(dialog, "arranger-drag-rows-keyboard-" + size);
                Check(Math.Abs(height - row.ActualHeight) < 1, size + " revealing the split chip changed row height.");
                await ArrangerFocusAsync(footer);
                await TapHeaderAsync(dialog);
                await Wait(() => split.Content is Viewbox && split.ActualWidth >= 44 && split.ActualHeight >= 44 && split.Opacity == 1,
                    size + " touch shows the 44 DIP icon-only split action");
                CheckTouchSize(split, size + " split");
                await CaptureDialogAsync(dialog, "arranger-drag-rows-touch-" + size);
                MovePointer(row);
                await Wait(() => split.Content is StackPanel, size + " the next mouse move restores fine-pointer controls");
            }

            async Task VerifySeasonInputModesAsync(string key, string size)
            {
                var row = SeasonRow(key);
                var header = VisiblePart<Grid>(dialog, "episode-order-header")!;
                var footer = Primary(dialog).IsEnabled ? Primary(dialog) : Command(dialog, "CloseButton");
                var rename = VisiblePart<Button>(dialog, "arranger-rename-" + key)!;
                var remove = VisiblePart<Button>(dialog, "arranger-delete-" + key)!;
                var choice = Find<RadioButton>(row, "arranger-season-" + key)!;
                CheckPlainChoice(choice);
                await ArrangerFocusAsync(footer);
                MovePointer(header);
                MovePointer(row);
                await Until(() => rename.Opacity == 1 && remove.Opacity == 1 && rename.ActualWidth < 44,
                    size + " fine hover shows compact season actions", () =>
                    $"rename={rename.ActualWidth}x{rename.ActualHeight}/{rename.Opacity}; delete={remove.ActualWidth}x{remove.ActualHeight}/{remove.Opacity}; " +
                    $"focus={ControlName(FocusManager.GetFocusedElement(root.XamlRoot))}; pointer=[{string.Join(" | ", pointerTrace)}]");
                await CaptureDialogAsync(dialog, "arranger-drag-season-actions-hover-" + size);
                MovePointer(header);
                await Wait(() => rename.Opacity == 0 && remove.Opacity == 0 && !rename.IsHitTestVisible,
                    size + " fine actions hide after leaving the row");
                await ArrangerFocusAsync(rename);
                await Wait(() => rename.Opacity == 1 && remove.Opacity == 1, size + " keyboard focus reveals season actions");
                await CaptureDialogAsync(dialog, "arranger-drag-season-actions-keyboard-" + size);
                await ArrangerFocusAsync(footer);
                await TapHeaderAsync(dialog);
                await Wait(() => rename.Opacity == 1 && remove.Opacity == 1 && rename.ActualHeight >= 44,
                    size + " touch shows season actions without hover");
                CheckTouchSize(rename, size + " rename");
                CheckTouchSize(remove, size + " delete");
                await CaptureDialogAsync(dialog, "arranger-drag-season-actions-touch-" + size);
                MovePointer(row);
                await Wait(() => rename.ActualHeight < 44, size + " mouse input restores compact season actions");
            }

            static void CheckTouchSize(FrameworkElement item, string id) =>
                Check(item.Visibility == Visibility.Visible && item.Opacity > 0 && item.ActualWidth >= 44 && item.ActualHeight >= 44,
                    $"Touch target {id} is {item.ActualWidth}x{item.ActualHeight}, opacity {item.Opacity}.");
        }
        finally
        {
            Release();
            window.AppWindow.Hide();
            window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
            if (presenter != null) presenter.IsAlwaysOnTop = wasTopmost;
            DragSetCursorPos(previous.X, previous.Y);
        }

        bool DragOwnsWindow(nint windowHandle)
        {
            ArrangerGetWindowThreadProcessId(windowHandle, out var process);
            return windowHandle != 0 && process == (uint)Environment.ProcessId;
        }

        bool CursorOwned() => DragGetCursorPos(out var location) && DragOwnsWindow(DragWindowFromPoint(location));

        // Seats the content again as the dialog does after its first layout. A slow page behind it can
        // deliver the arrangement before that, so the rows must keep working when it happens to them.
        async Task ReseatContentAsync(ContentDialog dialog, FrameworkElement row)
        {
            var unloaded = false;
            void OnUnloaded(object sender, RoutedEventArgs args) => unloaded = true;
            row.Unloaded += OnUnloaded;
            try
            {
                var surface = Desc<Border>(dialog).Single(border => border.Name == "BackgroundElement");
                var content = surface.Child;
                surface.Child = null;
                surface.Child = content;
                await Until(() => unloaded && row is { IsLoaded: true, ActualHeight: > 0 }, "season rows return after the dialog re-seats its content",
                    () => $"unloaded={unloaded}, loaded={row.IsLoaded}, height={row.ActualHeight}");
            }
            finally { row.Unloaded -= OnUnloaded; }
        }

        async Task BeginAsync(Button grip)
        {
            var downSeen = false;
            void OnDown(object sender, PointerRoutedEventArgs args)
            {
                downSeen = true;
                var point = args.GetCurrentPoint(root);
                Trace($"press {point.Position}, contact={point.IsInContact}, left={point.Properties.IsLeftButtonPressed}");
            }
            var listener = new PointerEventHandler(OnDown);
            grip.AddHandler(UIElement.PointerPressedEvent, listener, true);
            try
            {
                MovePointer(grip);
                Check(DragOwnsWindow(DragGetForegroundWindow()) && CursorOwned(),
                    "The foreground or cursor left the fixture before a pointer press.");
                mouseDown = true;
                DragMouseEvent(2, 0, 0, 0, 0);
                await Until(() => downSeen, "real pointer press reaches " + AutomationProperties.GetAutomationId(grip),
                    () => $"foreground owned={DragOwnsWindow(DragGetForegroundWindow())}, cursor owned={CursorOwned()}");
            }
            finally { grip.RemoveHandler(UIElement.PointerPressedEvent, listener); }
        }

        void MovePointer(FrameworkElement? target)
        {
            var point = ScreenPoint(target);
            // Inject movement through Windows' input pipeline so WinUI receives
            // both standalone hover and captured movement in the same way.
            var x = (uint)Math.Clamp(Math.Round((point.X - DragGetSystemMetrics(76)) * 65535d / (DragGetSystemMetrics(78) - 1)), 0, 65535);
            var y = (uint)Math.Clamp(Math.Round((point.Y - DragGetSystemMetrics(77)) * 65535d / (DragGetSystemMetrics(79) - 1)), 0, 65535);
            DragMouseEvent(0xE001, x, y, 0, 0); // move, absolute, virtual desktop, no coalescing
            if (!DragGetCursorPos(out var actual) || actual.X != point.X || actual.Y != point.Y)
                Check(DragSetCursorPos(point.X, point.Y), "Windows could not position the cursor on the fixture target.");
        }

        DragScreenPoint ScreenPoint(FrameworkElement? target)
        {
            Check(target is { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 }, "Native pointer target is not laid out.");
            var bounds = Bounds(target!, root);
            var scale = root.XamlRoot.RasterizationScale;
            var center = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
            var point = new DragScreenPoint { X = (int)Math.Round(center.X * scale), Y = (int)Math.Round(center.Y * scale) };
            Check(DragClientToScreen(hwnd, ref point) && DragOwnsWindow(DragWindowFromPoint(point)),
                "Native pointer target is outside the owned fixture window.");
            Trace($"aim {center.X:0},{center.Y:0}");
            return point;
        }

        async Task TapHeaderAsync(ContentDialog dialog)
        {
            if (!touchReady)
            {
                Check(InitializeTouchInjection(1, 3), $"Could not initialize Windows touch injection ({Marshal.GetLastWin32Error()}).");
                touchReady = true;
            }
            Check(DragOwnsWindow(DragGetForegroundWindow()), "Fixture lost foreground before touch.");
            var point = ScreenPoint(VisiblePart<Grid>(dialog, "episode-order-header"));
            var touch = new DragTouchInfo
            {
                Pointer = new DragPointerInfo { Type = 2, Id = 0, Flags = 0x10006, Pixel = point },
                Mask = 1,
                Contact = new DragTouchRect { Left = point.X - 2, Top = point.Y - 2, Right = point.X + 2, Bottom = point.Y + 2 },
            };
            await InjectFrameAsync("contact");
            try { await DrainInputAsync(dialog.DispatcherQueue); }
            finally
            {
                touch.Pointer.Flags = 0x40000;
                await InjectFrameAsync("release");
            }

            Task InjectFrameAsync(string phase) => Until(() =>
            {
                if (InjectTouchInput(1, in touch)) return true;
                var error = Marshal.GetLastWin32Error();
                Check(error == 21, $"Native touch {phase} failed ({error}) at {point.X},{point.Y}.");
                return false; // Windows asks for the same frame again within the input timestamp's resolution.
            }, "inject touch " + phase);
        }

        void Trace(string line)
        {
            if (pointerTrace.Count == 10) pointerTrace.Dequeue();
            pointerTrace.Enqueue(line);
        }

        void Release()
        {
            if (!mouseDown) return;
            mouseDown = false;
            DragMouseEvent(4, 0, 0, 0, 0);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DragScreenPoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DragPointerInfo
    {
        public uint Type, Id, Frame, Flags;
        public nint Device, Target;
        public DragScreenPoint Pixel, Himetric, PixelRaw, HimetricRaw;
        public uint Time, History;
        public int Input;
        public uint Keys;
        public ulong Counter;
        public uint ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DragTouchRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DragTouchInfo
    {
        public DragPointerInfo Pointer;
        public uint Flags, Mask;
        public DragTouchRect Contact, ContactRaw;
        public uint Orientation, Pressure;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool InitializeTouchInjection(uint maxCount, uint feedbackMode);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool InjectTouchInput(uint count, in DragTouchInfo contact);

    [DllImport("user32.dll", EntryPoint = "ClientToScreen")] private static extern bool DragClientToScreen(nint window, ref DragScreenPoint point);
    [DllImport("user32.dll", EntryPoint = "GetCursorPos")] private static extern bool DragGetCursorPos(out DragScreenPoint point);
    [DllImport("user32.dll", EntryPoint = "SetCursorPos")] private static extern bool DragSetCursorPos(int x, int y);
    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")] private static extern nint DragGetForegroundWindow();
    [DllImport("user32.dll", EntryPoint = "WindowFromPoint")] private static extern nint DragWindowFromPoint(DragScreenPoint point);
    [DllImport("user32.dll", EntryPoint = "GetSystemMetrics")] private static extern int DragGetSystemMetrics(int index);
    [DllImport("user32.dll", EntryPoint = "mouse_event")] private static extern void DragMouseEvent(uint flags, uint x, uint y, uint data, nuint extra);

    private sealed partial class Wire
    {
        private CustomSeasonEpisode[] _dragEpisodes = [];

        internal void SeedDragArrangement()
        {
            var keys = Enumerable.Range(1, 520).Select(index => "long-" + index).ToArray();
            _dragEpisodes = [new("target", "The Bridge", 2, 2, null, null, false, null),
                .. keys.Select((key, i) => new CustomSeasonEpisode(key, "Archive " + (i + 1), 3, i + 1, null, null, false, null))];
            _choice = new("tvdb", "dvd", "tmdb", "custom");
            _stored = new("tvdb", "dvd", "tmdb",
                [new(1, "Prologue", "Authored notes", ["pilot", "second", "other"], new("stored.jpg")),
                 new(2, "Bridge", "", ["target"]), new(3, "Archive", "", keys), new(0, "", "", ["behind"])]);
        }
    }
}
