using Microsoft.UI.Xaml.Controls;

namespace SiloPlayer.Views.Admin;

/// <summary>Bind labels as data so a large directory does not allocate a control per account.
/// Route values use the matching index, including when two accounts have the same label.</summary>
internal sealed class AdminAccountOptions
{
    private List<(string Id, string Label)> _choices = [];
    private object? _source;
    private string? _selected;
    private string? _missing;

    internal string? Selected(ComboBox picker)
    {
        var index = picker.SelectedIndex;
        return index >= 0 && index < _choices.Count ? _choices[index].Id : null;
    }

    // Call while the page suppresses selection changes during a filter refresh.
    internal void Set<T>(ComboBox picker, string all, IReadOnlyList<T>? users, Func<T, (string Id, string Label)> option,
        string? selected, string? missing)
    {
        // History repaints on activity. Avoid enumerating the same immutable account list on every paint.
        if (ReferenceEquals(users, _source) && selected == _selected && _missing == missing &&
            _choices.Count != 0 && _choices[0].Label == all && Selected(picker) == (selected ?? "all")) return;
        _source = users;
        _selected = selected;
        _missing = missing;
        var choices = new List<(string Id, string Label)>((users?.Count ?? 0) + 1) { ("all", all) };
        if (users != null) choices.AddRange(users.Select(option));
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
