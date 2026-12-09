namespace SiloPlayer.Core.Services.Admin;

/// <summary>What one edit of an address list changed and where focus goes next (official <c>AddressListField</c> <c>FocusTarget</c>).</summary>
/// <param name="Staged">The value the rows now stage: the entries joined with commas.</param>
/// <param name="Changed">The staged value is not the one before the edit, so the form is told.</param>
/// <param name="FocusRow">The id of the row that takes focus, or null.</param>
/// <param name="FocusAdd">Focus goes to the Add button.</param>
public sealed record AdminAddressListEdit(string Staged, bool Changed, int? FocusRow, bool FocusAdd);

/// <summary>
/// Split and join for a comma-separated list setting that the row editor shows one entry per row (official <c>addressList.ts</c>). The setting stays
/// one string; the server trims, lowercases, removes repeats and validates it when it is saved.
/// </summary>
public static class AdminAddressList
{
    private const char Separator = ',';

    /// <summary>The rows a saved value rebuilds into: the value split at commas. An empty value gives none.</summary>
    public static IReadOnlyList<string> Split(string value) => value.Length == 0 ? [] : value.Split(Separator);

    /// <summary>
    /// The value the rows stage: every row split at commas (a pasted list in one row becomes several entries), each piece trimmed, empty pieces
    /// dropped, order kept.
    /// </summary>
    public static string Join(IEnumerable<string> rows) =>
        string.Join(Separator, rows.SelectMany(row => row.Split(Separator)).Select(piece => piece.Trim()).Where(piece => piece.Length > 0));
}

/// <summary>
/// The rows of one address list editor (official <c>AddressListField</c>). The rows are the draft: an edit stages the entries joined with commas,
/// and the rows rebuild from the form's value only when that value is not the one this editor last staged (another administrator's change, a
/// Discard, or a save whose canonical value differs). A value typed back to the saved text keeps the row being typed in.
/// </summary>
public sealed class AdminAddressListDraft
{
    /// <summary>The most entries a list setting holds; the server refuses more. Add stops there.</summary>
    public const int MaxRows = 8;

    /// <summary>A row keeps its id across edits, so it keeps its input and its focus while its text changes.</summary>
    public sealed record Row(int Id, string Text);

    private static int _lastRowId;
    private IReadOnlyList<Row> _rows;

    public AdminAddressListDraft(string value)
    {
        _rows = RowsOf(value);
        Staged = value;
    }

    public IReadOnlyList<Row> Rows => _rows;
    public string Staged { get; private set; }
    public bool CanAdd => _rows.Count < MaxRows;

    private static Row NewRow(string text) => new(Interlocked.Increment(ref _lastRowId), text);
    private static IReadOnlyList<Row> RowsOf(string value) => AdminAddressList.Split(value).Select(NewRow).ToArray();

    /// <summary>Rebuilds the rows when <paramref name="value"/> is not the one this editor staged. Returns whether it did.</summary>
    public bool Reconcile(string value)
    {
        if (value == Staged) return false;
        _rows = RowsOf(value);
        Staged = value;
        return true;
    }

    private AdminAddressListEdit Edit(IReadOnlyList<Row> rows, int? focusRow, bool focusAdd)
    {
        var staged = AdminAddressList.Join(rows.Select(row => row.Text));
        var changed = staged != Staged;
        _rows = rows;
        Staged = staged;
        return new(staged, changed, focusRow, focusAdd);
    }

    /// <summary>A comma ends an entry: the text after it moves to new rows below, one entry per row, and focus goes to the last of them.</summary>
    public AdminAddressListEdit Change(int id, string text)
    {
        var parts = text.Split(',');
        var added = parts.Skip(1).Select(piece => NewRow(piece.TrimStart())).ToArray();
        var rows = _rows.SelectMany(row => row.Id == id ? new[] { new Row(id, parts[0]) }.Concat(added) : [row]).ToArray();
        return Edit(rows, added.Length > 0 ? added[^1].Id : null, focusAdd: false);
    }

    /// <summary>A new empty row at the end, which takes focus. The caller keeps Add disabled at <see cref="MaxRows"/>.</summary>
    public AdminAddressListEdit Add()
    {
        var row = NewRow("");
        return Edit([.. _rows, row], row.Id, focusAdd: false);
    }

    /// <summary>Removes the row at <paramref name="index"/>; focus goes to the row after it, else the one before it, else Add.</summary>
    public AdminAddressListEdit Remove(int index)
    {
        var neighbour = index + 1 < _rows.Count ? _rows[index + 1] : index - 1 >= 0 ? _rows[index - 1] : null;
        return Edit(_rows.Where((_, at) => at != index).ToArray(), neighbour?.Id, focusAdd: neighbour == null);
    }

    /// <summary>
    /// For each row, the position of its entry in the staged value, or -1 for a row with no entry (empty text). A row holds at most one entry, so
    /// this ties a fault the server's rules name by entry to the row to mark.
    /// </summary>
    public IReadOnlyList<int> EntryIndexes()
    {
        var next = 0;
        return _rows.Select(row => row.Text.Trim().Length == 0 ? -1 : next++).ToArray();
    }
}
