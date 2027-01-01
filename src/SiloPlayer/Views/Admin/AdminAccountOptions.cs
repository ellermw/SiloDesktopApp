using Microsoft.UI.Xaml.Controls;

namespace SiloPlayer.Views.Admin;

/// <summary>Bind labels as data so a large directory does not allocate a control per account.
/// Route values use the matching index, including when two accounts have the same label.</summary>
internal sealed class AdminAccountOptions
{
    private List<(string Id, string Label)> _choices = [];

    internal string? Selected(ComboBox picker)
    {
        var index = picker.SelectedIndex;
        return index >= 0 && index < _choices.Count ? _choices[index].Id : null;
    }

    // Call while the page suppresses selection changes during a filter refresh.
    internal void Set(ComboBox picker, string all, IEnumerable<(string Id, string Label)>? users,
        string? selected, string? missing)
    {
        var choices = new List<(string Id, string Label)> { ("all", all) };
        if (users != null) choices.AddRange(users);
        var index = selected == null ? 0 : choices.FindIndex(item => item.Id == selected);
        if (index < 0 && selected != null)
        {
            index = choices.Count;
            choices.Add((selected, missing ?? selected));
        }
        if (!_choices.SequenceEqual(choices))
        {
            _choices = choices;
            picker.ItemsSource = choices.Select(item => item.Label).ToArray();
        }
        if (picker.SelectedIndex != index) picker.SelectedIndex = index;
    }
}
