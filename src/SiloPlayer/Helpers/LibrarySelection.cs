using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Helpers;

/// <summary>Keep saved library IDs until the viewer explicitly removes them.</summary>
internal static class LibrarySelection
{
    internal static void AddUnavailable(StackPanel panel, ICollection<int> selected,
        IReadOnlyCollection<Library> libraries, Action changed)
    {
        // Empty is also the loading state. It does not prove anything was deleted.
        if (libraries.Count == 0 || selected.Count == 0) return;
        var missing = selected.Except(libraries.Select(library => library.Id)).ToArray();
        if (missing.Length == 0) return;

        var label = Count(missing.Length, unavailable: true);
        var help = CollectionText.Get("web.profiles.librarySelect.unavailableHelp", "Deleted or hidden");
        var row = new CheckBox
        {
            IsChecked = true, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = help, FontSize = 12, TextWrapping = TextWrapping.Wrap,
                        Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"] }
                }
            }
        };
        AutomationProperties.SetName(row, label);
        AutomationProperties.SetHelpText(row, help);
        row.Unchecked += (_, _) =>
        {
            // A smart query can contain the same ID more than once.
            foreach (var id in missing)
                while (selected.Remove(id)) { }
            panel.Children.Remove(row);
            changed();
        };
        panel.Children.Add(row);
    }

    internal static string Summary(IReadOnlyCollection<int> ids, IReadOnlyCollection<Library> libraries, string empty)
    {
        if (ids.Count == 0) return empty;
        var names = ids.Select(id => libraries.FirstOrDefault(library => library.Id == id)?.Name)
            .Where(name => !string.IsNullOrEmpty(name)).Take(2).ToArray();
        if (names.Length == 0) return Count(ids.Count, unavailable: libraries.Count > 0);
        if (ids.Count == 1) return names[0]!;
        if (ids.Count == 2 && names.Length == 2)
            return CollectionText.Get("web.profiles.librarySelect.pair", $"{names[0]}, {names[1]}",
                ("first", names[0]), ("second", names[1]));
        var more = ids.Count - 1;
        return CollectionText.Get("web.profiles.librarySelect.more", $"{names[0]} +{CollectionText.Number(more)} more",
            ("name", names[0]), ("count", more), ("count_text", CollectionText.Number(more)));
    }

    private static string Count(int count, bool unavailable)
    {
        var number = CollectionText.Number(count);
        return CollectionText.Get(unavailable ? "web.profiles.librarySelect.unavailable" : "web.profiles.libraries.count",
            unavailable ? count == 1 ? $"{number} unavailable library" : $"{number} unavailable libraries"
                        : count == 1 ? $"{number} library" : $"{number} libraries",
            ("count", count), ("count_text", number));
    }
}
