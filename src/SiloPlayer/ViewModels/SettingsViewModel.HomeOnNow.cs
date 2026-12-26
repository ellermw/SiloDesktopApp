using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services.HomeOnNow;

namespace SiloPlayer.ViewModels;

// The On Now rows of the Home editors (official useOnNowEditing). They are not sections: they are listed among them and
// written through their own ETag-guarded route, so a section save never touches them.
public partial class SettingsViewModel
{
    private List<HomeOnNowEditRow> _onNowRows = [];
    private string? _onNowETag;
    private Task _onNowWrite = Task.CompletedTask;
    private Task _homeMove = Task.CompletedTask;
    private bool _lastHomeSaveFailed;

    public IReadOnlyList<HomeOnNowEditRow> HomeOnNowRows => _onNowRows;
    /// <summary>Live TV is on for the profile on Home: rows can be added.</summary>
    public bool HomeOnNowOffered { get; private set; }
    public event Action? HomeOnNowRowsChanged;

    private static HomeOnNowStore? OnNowStore => App.Services?.GetService<HomeOnNowStore>();

    private sealed record OnNowRead(bool Offered, List<HomeOnNowEditRow> Rows, string? ETag, bool Failed);

    // Home only. A server without Live TV leaves the ordinary sections editable.
    private static async Task<OnNowRead> ReadHomeOnNowAsync(string scope, ApiRequestContext context)
    {
        var none = new OnNowRead(false, [], null, false);
        if (scope != "home" || OnNowStore is not { } store) return none;
        try
        {
            if (await store.GetCapabilitiesAsync(context) is not { Available: true }) return none;
            var read = await store.Api.GetRowsAsync(context, editing: true);
            return new(true, read.Items.Select(HomeOnNowEditRow.From).ToList(), read.ETag, false);
        }
        catch (ApiException ex) when (HomeOnNowApi.IsMissing(ex) || ex.StatusCode == 409) { return none; }
        catch (Exception ex) when (HomeOnNowApi.IsReadFailure(ex))
        {
            // Nothing may change until the rows are read: a save sends the whole list.
            return new(true, [], null, true);
        }
    }

    private void ApplyHomeOnNow(OnNowRead? read)
    {
        _onNowRows = read?.Rows ?? [];
        _onNowETag = read?.ETag;
        HomeOnNowOffered = read is { Offered: true, Failed: false };
        HomeOnNowRowsChanged?.Invoke();
    }

    /// <summary>The page's list: the sections with the On Now rows among them.</summary>
    public List<HomeOnNowPlaceSlot<SettingsSectionEntry, HomeOnNowEditRow>> HomeRowSlots()
        => HomeOnNowLayout.Merge(HomeSections, section => section.Id, _onNowRows, row => row.After);

    public List<string> HomeRowOrder => HomeRowSlots().Select(slot => slot.Section?.Id ?? slot.Row!.EditorId).ToList();

    /// <summary>
    /// Moves a row or a section to a place in the list. The On Now rows are saved first and the sections after: when
    /// the rows cannot be placed, the sections stay where they are too.
    /// </summary>
    public Task MoveHomeRowAsync(string movedId, int targetIndex)
    {
        if (!HomeRowsLoadedForCurrentScope || !_onNowWrite.IsCompleted
            || (HomeOnNowOffered && (IsSavingHomeSections || !_homeMove.IsCompleted))) return Task.CompletedTask;
        // Section-only edits queue the latest order immediately. Navigation still waits for every move.
        var move = MoveAndSaveAsync(movedId, targetIndex);
        _homeMove = _homeMove.IsCompleted ? move : Task.WhenAll(_homeMove, move);
        return move;
    }

    private async Task MoveAndSaveAsync(string movedId, int targetIndex)
    {
        var order = HomeRowOrder;
        if (!order.Remove(movedId)) return;
        order.Insert(Math.Clamp(targetIndex, 0, order.Count), movedId);
        var placed = HomeOnNowEditing.Place(order, _onNowRows);
        var sections = order.Where(id => !HomeOnNowEditRow.IsEditorId(id)).ToList();
        var sectionsMoved = !sections.SequenceEqual(HomeSections.Select(section => section.Id));
        if (placed != null && !await WriteHomeOnNowAsync(placed)) return;
        if (!sectionsMoved || !CanEditHomeSections) return;
        for (var index = 0; index < sections.Count; index++)
        {
            var section = HomeSections.FirstOrDefault(candidate => candidate.Id == sections[index]);
            if (section == null) continue;
            var current = HomeSections.IndexOf(section);
            if (current != index && index < HomeSections.Count) HomeSections.Move(current, index);
        }
        await SaveHomeSectionsCommand.ExecuteAsync(HomeOnNowEditRow.IsEditorId(movedId) ? null : movedId);
        if (placed != null && _lastHomeSaveFailed)
            ErrorMessage = HomeOnNowText.T("web.settings.homeScreen.onNowMovedOthersNot",
                "Your On Now rows moved, but your other rows did not. The list shows what was saved.");
    }

    public Task<bool> AddHomeOnNowRowAsync(string title, HomeOnNowSource source, int itemLimit)
        => WriteHomeOnNowAsync([.. _onNowRows, HomeOnNowEditRow.New(title, source, itemLimit, HomeSections.LastOrDefault()?.Id)]);

    public Task<bool> ChangeHomeOnNowRowAsync(string editorId, Func<HomeOnNowEditRow, HomeOnNowEditRow> change)
        => _onNowRows.Any(row => row.EditorId == editorId)
            ? WriteHomeOnNowAsync(_onNowRows.Select(row => row.EditorId == editorId ? change(row) : row).ToList())
            : Task.FromResult(false);

    public Task<bool> RemoveHomeOnNowRowAsync(string editorId) => WriteHomeOnNowAsync(HomeOnNowEditing.Remove(_onNowRows, editorId));

    /// <summary>Replaces the rows over the ones read, then reads them again, saved or not.</summary>
    private Task<bool> WriteHomeOnNowAsync(List<HomeOnNowEditRow> next)
    {
        if (IsSavingHomeSections || _homeWriteCompletion != null || !HomeRowsLoadedForCurrentScope || !HomeOnNowOffered
            || _onNowETag is not { } etag || OnNowStore is not { } store)
        {
            ErrorMessage = IsSavingHomeSections ? "Wait for your rows to finish saving." : "Reload this layout before saving.";
            HomeOnNowRowsChanged?.Invoke();
            return Task.FromResult(false);
        }
        var write = SendHomeOnNowAsync(store, next, etag, _homeSectionsContext!.Value);
        _onNowWrite = write;
        return write;
    }

    private async Task<bool> SendHomeOnNowAsync(HomeOnNowStore store, List<HomeOnNowEditRow> next, string etag, ApiRequestContext context)
    {
        var scope = _loadedHomeScope;
        var generation = ++_homeLoadGeneration;
        bool Current() => generation == _homeLoadGeneration && _settingsApi.IsCurrentContext(context) && GetSectionScope() == scope;
        IsSavingHomeSections = true;
        CanEditHomeSections = false;
        ErrorMessage = null;
        // The list shows the change at once.
        _onNowRows = next;
        HomeOnNowRowsChanged?.Invoke();
        var saved = false;
        try
        {
            await store.Api.ReplaceRowsAsync(context, next.Select(row => row.ToWrite()).ToList(), etag);
            saved = true;
        }
        catch (Exception ex) when (HomeOnNowApi.IsReadFailure(ex))
        {
            if (Current()) ErrorMessage = SiloPlayer.Core.Localization.AppStrings.Get("web.settings.homeScreen.saveFailed", null, "Could not save your rows");
        }
        finally
        {
            OnNowRead? read = null;
            try
            {
                store.NoteRowsWritten(context);
                if (Current()) read = await ReadHomeOnNowAsync(scope.Scope, context);
            }
            finally
            {
                IsSavingHomeSections = false;
                if (generation == _homeLoadGeneration)
                {
                    CanEditHomeSections = Current() && read is { Failed: false };
                    HomeSectionsEditStateMessage = CanEditHomeSections ? null : "Saved section state failed to load. Editing is disabled.";
                    ApplyHomeOnNow(Current() ? read : null);
                    if (saved && CanEditHomeSections) ShowStatus("Home rows saved");
                }
            }
        }
        return saved;
    }
}
