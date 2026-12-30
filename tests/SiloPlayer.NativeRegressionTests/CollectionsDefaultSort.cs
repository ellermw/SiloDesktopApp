using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Views;

internal static partial class CollectionsPresentationNativeFixture
{
    // The sort menu's "Default (...)" choice: it removes the saved sort, shows the creator's, and never moves the toolbar.
    private sealed partial class Run
    {
        internal async Task DefaultSortAsync(ToastContainer toasts)
        {
            const string clear = "DELETE /api/v2/collections/sort-preference?collection_kind=library&collection_id=srv-sort";
            foreach (var width in new[] { 1280, 460 })
            {
                wire.Reset(own: 1, shared: 0, libraries: 1);
                wire.Described("srv-sort", libraryId: 1, description: "Sorted.", backdrop: false);
                wire.DefaultSort("srv-sort", "release_date", "asc");
                wire.SavedSort = ("title", "asc");
                var (frame, page) = await OpenCollection(width, 900, new CollectionBrowsePage.NavArgs { CollectionId = "srv-sort", Title = "Server picks", LibraryId = 1 });
                try
                {
                    var sort = (ComboBox)page.FindName("SortCombo"); var order = (ComboBox)page.FindName("OrderCombo");
                    var posters = (ItemsRepeater)page.FindName("PosterRepeater");
                    string Shown(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? "<none>";
                    string First() => (sort.Items.FirstOrDefault() as ComboBoxItem)?.Content?.ToString() ?? "";
                    ComboBoxItem Row(string tag) => sort.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, tag));
                    Windows.Foundation.Point At(FrameworkElement element) => element.TransformToVisual(page).TransformPoint(new(0, 0));
                    await Until(() => Shown(sort) == "title" && First() == "Default (Release Date)" && posters.TryGetElement(0) != null,
                        () => $"shown={Shown(sort)} first={First()}");
                    Check(Equals(((ComboBoxItem)sort.Items[1]).Tag, ""), "Default leads the list, above Collection Order.");
                    await Task.Delay(200);
                    var places = (Sort: At(sort), Order: At(order));
                    await CaptureDropDown(sort, $"collections-default-sort-menu-{width}.png");

                    wire.SortResetGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    var reads = wire.CatalogCount;
                    sort.SelectedIndex = 0;
                    await Until(() => wire.SortWrites.Count == 1);
                    Check(wire.SortWrites[0] == clear, "Default deletes the saved sort of this collection: " + wire.SortWrites[0]);
                    Check(Shown(sort) == "release_date" && Shown(order) == "asc" && !order.IsEnabled, $"The menu shows the creator's sort, not the action: {Shown(sort)}/{Shown(order)}.");
                    await Task.Delay(250);
                    Check(wire.CatalogCount == reads, "The list is not read before the reset is stored.");
                    wire.SortResetGate.SetResult(true);
                    await Until(() => wire.CatalogCount == reads + 1 && order.IsEnabled && posters.TryGetElement(0) != null);
                    Check(!wire.LastCatalogQuery.Contains("sort=") && Shown(sort) == "release_date" && Shown(order) == "asc",
                        $"The read after the reset leaves the sort to the server: {wire.LastCatalogQuery}");
                    await Layout(frame, width, 900);
                    Check(Math.Abs(At(sort).X - places.Sort.X) < 1 && Math.Abs(At(sort).Y - places.Sort.Y) < 1, "The sort control stays where it was.");
                    await Capture(page, $"collections-default-sort-applied-{width}.png");

                    // A failed reset says so and shows the saved sort again.
                    wire.SortWrites.Clear();
                    sort.SelectedItem = Row("title");
                    await Until(() => wire.SortWrites.Count == 1 && order.IsEnabled && posters.TryGetElement(0) != null);
                    wire.FailSortReset = true; reads = wire.CatalogCount;
                    sort.SelectedIndex = 0;
                    await Until(() => Descendants<TextBlock>(toasts).Any(text => text.Text == "Couldn't switch to the default sort"));
                    await Until(() => wire.CatalogCount == reads + 1 && Shown(sort) == "title" && order.IsEnabled && posters.TryGetElement(0) != null,
                        () => $"reads={wire.CatalogCount - reads} shown={Shown(sort)}");
                    Check(wire.LastCatalogQuery.Contains("sort=title") && Shown(order) == "asc", "The saved sort is read and shown again: " + wire.LastCatalogQuery);

                    // A sort picked during the reset is saved after it.
                    wire.FailSortReset = false; wire.SortWrites.Clear();
                    wire.SortResetGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    sort.SelectedIndex = 0;
                    await Until(() => wire.SortWrites.Count == 1);
                    sort.SelectedItem = Row("year");
                    await Task.Delay(250);
                    Check(wire.SortWrites.Count == 1, "The new pick waits for the reset.");
                    wire.SortResetGate.SetResult(true);
                    await Until(() => wire.SortWrites.Count == 2 && wire.LastCatalogQuery.Contains("sort=-year") && posters.TryGetElement(0) != null);
                    Check(wire.SortWrites[0] == clear && wire.SortWrites[1].StartsWith("PUT ") && wire.SortWrites[1].Contains("\"field\":\"year\"") && Shown(sort) == "year",
                        "The pick is saved after the reset: " + string.Join(" | ", wire.SortWrites));
                }
                finally { wire.SortResetGate?.TrySetResult(true); parent.Children.Remove(frame); }
            }

            // Without a default of its own a collection offers none.
            wire.Reset(own: 1, shared: 0, libraries: 1);
            wire.Described("srv-plain", libraryId: 1, description: "Unsorted.", backdrop: false);
            var (plainFrame, plain) = await OpenCollection(1280, 900, new CollectionBrowsePage.NavArgs { CollectionId = "srv-plain", Title = "Plain", LibraryId = 1 });
            try
            {
                var sort = (ComboBox)plain.FindName("SortCombo");
                await Until(() => ((ExpandableDescription)plain.FindName("CollectionDescription")).Visibility == Visibility.Visible);
                Check(Equals(((ComboBoxItem)sort.Items[0]).Tag, ""), "A collection without a default sort has no Default choice.");
            }
            finally { parent.Children.Remove(plainFrame); }
            Log("PASS: collection default sort: named first choice, delete then read, failure restores the saved sort, a pick during the reset is saved after it, no entry without a default.");
        }

        private async Task CaptureDropDown(ComboBox combo, string name)
        {
            combo.IsDropDownOpen = true;
            await Task.Delay(350);
            // The list itself, not the popup's transparent light-dismiss layer.
            var row = (ComboBoxItem)combo.Items[0];
            await Until(() => row.ActualHeight > 0);
            DependencyObject? list = row;
            while (list is not null and not Border { Name: "PopupBorder" }) list = VisualTreeHelper.GetParent(list);
            Check(list is FrameworkElement, "The open sort list has no surface to capture.");
            // It opens at the selected sort: show the top, where the Default choice leads.
            Descendants<ScrollViewer>(list!).First().ChangeView(null, 0, null, true);
            await Task.Delay(200);
            await Capture((FrameworkElement)list!, name);
            combo.IsDropDownOpen = false;
            await Task.Delay(200);
        }
    }
}
