using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Messaging;

namespace SiloPlayer.ViewModels;

/// <summary>Shows a <see cref="TasteSeedSession"/> as observable cards; the session holds the picker's rules.</summary>
public partial class TasteSeedViewModel(RecommendationsApi recommendationsApi) : ObservableObject
{
    private static long _refreshGeneration;
    private readonly Dictionary<string, TasteSeedItemViewModel> _cards = new(StringComparer.Ordinal);
    private CancellationTokenSource? _loadCts;
    private TasteSeedSession? _session;
    private Exception? _saveFailure;

    /// <summary>The browse grid. It only grows: a card that is shown never moves.</summary>
    public ObservableCollection<TasteSeedItemViewModel> Items { get; } = [];
    /// <summary>The open refine round, frozen when it opened.</summary>
    public ObservableCollection<TasteSeedItemViewModel> RoundItems { get; } = [];
    /// <summary>The last three picks, in the order they were made.</summary>
    public IReadOnlyList<TasteSeedItemViewModel> Picks { get; private set; } = [];
    public TasteSeedSession? Session => _session;
    /// <summary>Anything the picker draws may have changed.</summary>
    public event Action? Changed;

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isLoadingMore;
    [ObservableProperty] private bool _isSaving;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private string? _statusMessage;
    [ObservableProperty] private int _selectedCount;
    [ObservableProperty] private bool _hasItems;
    [ObservableProperty] private bool _showEmptyState;
    [ObservableProperty] private bool _hasMore;

    public bool CanSubmit => SelectedCount >= TasteSeedSession.MinimumPicks && !IsSaving && _session?.NeedsRefresh != true;
    public string SelectionSummary
    {
        get
        {
            var arguments = new Dictionary<string, object?>
            {
                ["count"] = SelectedCount == 0 ? TasteSeedSession.MinimumPicks : SelectedCount,
                ["remaining"] = TasteSeedSession.MinimumPicks - SelectedCount,
            };
            return AppStrings.Get(SelectedCount == 0 ? "web.home.tasteSeed.prompt"
                : SelectedCount < TasteSeedSession.MinimumPicks ? "web.home.tasteSeed.selectedCountMore"
                : "web.home.tasteSeed.selectedCount", arguments);
        }
    }

    public async Task LoadAsync()
    {
        var owner = new CancellationTokenSource();
        Retire(Interlocked.Exchange(ref _loadCts, owner));
        if (_session != null) _session.Changed -= Sync;
        var session = _session = new TasteSeedSession(recommendationsApi);
        _saveFailure = null;
        TasteSeedReads.Watch(recommendationsApi);
        _cards.Clear();
        Items.Clear();
        RoundItems.Clear();
        StatusMessage = "";
        ErrorMessage = null;
        session.Changed += Sync;
        await session.LoadAsync(owner.Token);
    }

    public Task LoadMoreAsync() => _session is { CanBrowseMore: true } session
        ? session.BrowseMoreAsync(Token) : Task.CompletedTask;

    public Task RetryLoadAsync() => _session?.RetryLoadAsync(Token) ?? Task.CompletedTask;

    public Task<bool> RefineAsync() => _session?.RefineAsync(Token) ?? Task.FromResult(false);

    public void Back() => _session?.Back();

    public void Toggle(TasteSeedItemViewModel item) => _session?.Toggle(item.ContentId, !item.IsSelected);

    public async Task<bool> SubmitAsync()
    {
        if (!CanSubmit || _session is not { } session) return false;
        _saveFailure = null;
        StatusMessage = "";
        ErrorMessage = null;
        var outcome = await session.SaveAsync();
        LastOutcome = outcome;
        // The server may have committed picks whose answer was lost, so any write refreshes what it can change.
        if (outcome.Sent) Publish(session, outcome.Confirmed);
        if (outcome.Saved)
        {
            if (outcome.Sent && (outcome.Added > 0 || outcome.Removed == 0))
                StatusMessage = AppStrings.Get("web.home.tasteSeed.added", new Dictionary<string, object?> { ["count"] = outcome.Added });
            return true;
        }
        _saveFailure = outcome.Failure ?? session.SaveError?.InnerException;
        ErrorMessage = SaveFailureText(_saveFailure);
        return false;
    }

    public TasteSeedSaveOutcome? LastOutcome { get; private set; }

    /// <summary>The server's own words for a rejection; otherwise the WebUI's sentence, never developer text.</summary>
    public static string SaveFailureText(Exception? failure) => failure is ApiException problem
        ? ApiProblemText.Display(problem, AppStrings.Get("web.home.tasteSeed.saveFailed", fallback: "Failed to save your picks"))
        : AppStrings.Get("web.home.tasteSeed.saveFailed", fallback: "Failed to save your picks");

    public async Task<TasteSeedRecoveryNotice> RefreshPendingAsync()
        => _session is { } session ? await session.RefreshPendingAsync(confirmed => Publish(session, confirmed))
            : TasteSeedRecoveryNotice.None;

    public async Task<(TasteSeedRecoveryNotice Notice, int Added)> RetryPendingAsync()
    {
        if (_session is not { } session) return (TasteSeedRecoveryNotice.None, 0);
        var ids = session.PendingIds;
        var removal = session.PendingIsRemoval;
        var result = await session.RetryPendingAsync();
        if (result.Notice == TasteSeedRecoveryNotice.None) return result;
        var confirmed = result.Notice is TasteSeedRecoveryNotice.Added or TasteSeedRecoveryNotice.Removed
            ? ids.ToDictionary(id => id, _ => !removal) : new Dictionary<string, bool>();
        Publish(session, confirmed);
        return result;
    }

    public void SkipPending() => _session?.SkipPending();

    public void Cancel() => Retire(Interlocked.Exchange(ref _loadCts, null));

    private CancellationToken Token => _loadCts?.Token ?? new CancellationToken(canceled: true);

    private static void Retire(CancellationTokenSource? source)
    {
        source?.Cancel();
        source?.Dispose();
    }

    private TasteSeedItemViewModel Card(MediaItem item)
    {
        if (!_cards.TryGetValue(item.ContentId, out var card))
            _cards[item.ContentId] = card = new TasteSeedItemViewModel(item);
        return card;
    }

    // Changes the affected cards in place: the grid is never rebuilt for a pick or a new page.
    private void Sync()
    {
        if (_session is not { } session) return;
        var selected = session.Selected;
        var picked = selected.Select(item => item.ContentId).ToHashSet(StringComparer.Ordinal);
        Append(Items, session.Browsed);
        var round = session.RoundCards;
        if (!RoundItems.Select(card => card.ContentId).SequenceEqual(round.Select(item => item.ContentId)))
        {
            RoundItems.Clear();
            foreach (var item in round) RoundItems.Add(Card(item));
        }
        Picks = selected.TakeLast(TasteSeedSession.MinimumPicks).Select(Card).ToList();
        foreach (var card in _cards.Values)
        {
            card.IsLocked = session.IsLocked(card.ContentId);
            card.IsEnabled = !card.IsLocked && !session.LockPicks;
            card.IsSelected = picked.Contains(card.ContentId);
        }
        IsLoading = session.IsLoading;
        IsLoadingMore = session.IsFetchingNextPage && session.CurrentRound == null;
        IsSaving = session.IsSaving;
        SelectedCount = selected.Count;
        HasItems = session.HasItems;
        HasMore = session.MoreToBrowse;
        ShowEmptyState = session.IsEmpty;
        if (session.LoadError is { } failure)
            ErrorMessage = failure is ApiException problem ? ApiProblemText.Display(problem) : failure.Message;
        else if (_saveFailure == null)
            ErrorMessage = null;
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(CanSubmit));
        Changed?.Invoke();
    }

    private void Append(ObservableCollection<TasteSeedItemViewModel> cards, IReadOnlyList<MediaItem> items)
    {
        for (var index = 0; index < items.Count; index++)
        {
            if (index == cards.Count) cards.Add(Card(items[index]));
            else if (cards[index].ContentId != items[index].ContentId) cards[index] = Card(items[index]);
        }
        while (cards.Count > items.Count) cards.RemoveAt(cards.Count - 1);
    }

    // The WebUI invalidates its media surfaces and recommendations once a write settles.
    private void Publish(TasteSeedSession session, IReadOnlyDictionary<string, bool> confirmed)
    {
        if (!session.IsCurrentOwner) return;
        foreach (var (id, favorite) in confirmed)
            WeakReferenceMessenger.Default.Send(new MediaSurfaceChanged(
                favorite ? MediaSurfaceChangeKind.FavoriteAdded : MediaSurfaceChangeKind.FavoriteRemoved, id));
        _ = RefreshRecommendationsAsync(recommendationsApi, session.Owner);
    }

    // Invalidate before navigation, then cover slower server recomputations at the
    // web client's offsets. Only the latest save outlives its picker visit.
    private static async Task RefreshRecommendationsAsync(RecommendationsApi api, ApiIdentityContext owner)
    {
        var generation = ++_refreshGeneration;
        WeakReferenceMessenger.Default.Send(new RecommendationsInvalidated(owner));
        var previous = 0;
        foreach (var seconds in new[] { 3, 15, 45, 125, 245 })
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds - previous));
            if (generation != _refreshGeneration || api.CaptureIdentityContext() != owner) return;
            WeakReferenceMessenger.Default.Send(new RecommendationsInvalidated(owner));
            previous = seconds;
        }
    }
}

/// <summary>The picker's kept lineup: read ahead from Settings and the tour, and dropped when a favorite changes.</summary>
internal static class TasteSeedReads
{
    private static readonly object Recipient = new();
    private static WeakReference<RecommendationsApi>? _api;

    public static void Watch(RecommendationsApi api)
    {
        _api = new(api);
        var messenger = WeakReferenceMessenger.Default;
        if (!messenger.IsRegistered<MediaSurfaceChanged>(Recipient))
            messenger.Register<MediaSurfaceChanged>(Recipient, static (_, change) =>
            {
                if (change.Kind is MediaSurfaceChangeKind.FavoriteAdded or MediaSurfaceChangeKind.FavoriteRemoved) Drop();
            });
        if (!messenger.IsRegistered<MediaStateInvalidated>(Recipient))
            messenger.Register<MediaStateInvalidated>(Recipient, static (_, _) => Drop());
    }

    public static void Prefetch(RecommendationsApi api)
    {
        Watch(api);
        api.TasteSeedPages.Prefetch();
    }

    private static void Drop()
    {
        if (_api?.TryGetTarget(out var api) == true) api.TasteSeedPages.Clear();
    }
}

public partial class TasteSeedItemViewModel(MediaItem item) : ObservableObject
{
    public MediaItem Item { get; } = item;
    public string ContentId => Item.ContentId;
    public string Title => Item.Title;
    /// <summary>"Movie · 2001", or the type alone without a year.</summary>
    public string Meta
    {
        get
        {
            var type = AppStrings.Get(Item.Type == "series" ? "web.detail.hero.typeSeries" : "web.detail.hero.typeMovie",
                fallback: Item.Type == "series" ? "Series" : "Movie");
            return Item.Year > 0 ? $"{type} · {Item.Year}" : type;
        }
    }
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isLocked;
    [ObservableProperty] private bool _isEnabled = true;
    public string AccessibleName => AppStrings.Get(IsSelected ? "web.home.tasteSeed.deselectTitle" : "web.home.tasteSeed.selectTitle", new Dictionary<string, object?> { ["title"] = Title });
    internal void RefreshLocalization()
    {
        OnPropertyChanged(nameof(Meta));
        OnPropertyChanged(nameof(AccessibleName));
    }

    partial void OnIsSelectedChanged(bool value) => OnPropertyChanged(nameof(AccessibleName));
}
