using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Messaging;

namespace SiloPlayer.ViewModels;

public sealed record RecommendationSectionNavigationArgs(string Kind, string? Key, string Title, string? TitleKey = null, Dictionary<string, string>? TitleArgs = null);

public partial class RecommendationSectionViewModel : ObservableObject
{
    private readonly RecommendationsApi _recommendationsApi;
    private CancellationTokenSource? _loadCts;
    private RecommendationSectionNavigationArgs? _currentArgs;
    // The section and access context whose items are held, set once a load has applied them.
    private RecommendationSectionNavigationArgs? _loadedArgs;
    private ApiRequestContext? _loadedContext;
    private bool _sectionDirty;

    public RecommendationSectionViewModel(RecommendationsApi recommendationsApi)
    {
        _recommendationsApi = recommendationsApi;
        WeakReferenceMessenger.Default.Register<MediaSurfaceChanged>(this, (_, change) =>
        {
            if (change.Kind != MediaSurfaceChangeKind.ItemMetadataRefreshed
                || change.Context is { } context && !_recommendationsApi.IsCurrentContext(context)) return;
            InvalidateSection();
        });
        WeakReferenceMessenger.Default.Register<RecommendationsInvalidated>(this, (_, change) =>
        {
            if (_recommendationsApi.CaptureIdentityContext() == change.Owner)
                InvalidateSection();
        });
        WeakReferenceMessenger.Default.Register<NotInterestedChange>(this, (_, change) =>
        {
            if (!_recommendationsApi.IsCurrentContext(change.Context)) return;
            // A section kept for Back drops the title too, without a reload while it is away.
            if (change.Marked == true)
                for (var index = Items.Count - 1; index >= 0; index--)
                    if (Items[index].ContentId == change.ItemId) Items.RemoveAt(index);
            if (change.Marked != true)
            {
                // Invalidate before refreshing: cancellation or failure must not keep a stale section for Back.
                _loadedArgs = null;
                _loadedContext = null;
            }
            if (_currentArgs != null) _ = LoadAsync(_currentArgs);
        });
    }

    private void InvalidateSection()
    {
        // Invalidate even while kept offscreen; only the active section rereads.
        _sectionDirty = true;
        if (_currentArgs != null) _ = LoadAsync(_currentArgs);
    }

    public ObservableCollection<MediaItem> Items { get; } = [];

    [ObservableProperty] private string _title = "Recommendations";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string? _errorMessage;

    public async Task LoadAsync(RecommendationSectionNavigationArgs args, CancellationToken ct = default)
    {
        _currentArgs = args;
        var context = _recommendationsApi.CaptureContext();
        var owner = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var previous = Interlocked.Exchange(ref _loadCts, owner);
        previous?.Cancel();

        IsLoading = Items.Count == 0;
        SetLocalizedMessage(nameof(ErrorMessage), () => null, value => ErrorMessage = value);
        var titleArgs = SiloPlayer.Core.Localization.SectionTitles.CopyArguments(args.TitleArgs);
        SetLocalizedMessage(nameof(Title), () => string.IsNullOrWhiteSpace(args.Title) ? GetFallbackTitle(args.Kind, args.Key)
            : SiloPlayer.Core.Localization.AppStrings.ServerText(args.TitleKey, titleArgs, args.Title), value => Title = value ?? "");

        try
        {
            var response = await _recommendationsApi.GetSectionAsync(args.Kind, args.Key, owner.Token);
            owner.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(Volatile.Read(ref _loadCts), owner) || !_recommendationsApi.IsCurrentContext(context)) return;

            if (!string.IsNullOrWhiteSpace(response.Label))
            {
                var responseArgs = SiloPlayer.Core.Localization.SectionTitles.CopyArguments(response.TitleArgs);
                SetLocalizedMessage(nameof(Title), () => SiloPlayer.Core.Localization.AppStrings.ServerText(response.TitleKey, responseArgs, response.Label), value => Title = value ?? "");
            }

            MediaItemCollectionReconciler.Apply(Items, response.Items.Where(item => item.UserState?.NotInterested != true).ToArray());
            _loadedArgs = args;
            _loadedContext = context;
            _sectionDirty = false;
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested)
        {
            // Superseded or navigated away.
        }
        catch (Exception ex)
        {
            if (!_recommendationsApi.IsCurrentContext(context) || !ReferenceEquals(Volatile.Read(ref _loadCts), owner)) return;
            System.Diagnostics.Debug.WriteLine($"Recommendation section load failed: {ex}");
            if (Items.Count == 0) SetLocalizedMessage(nameof(ErrorMessage), () => SiloPlayer.Core.Localization.AppStrings.Get("web.recommendations.sectionLoadFailed", fallback: "Failed to load this section."), value => ErrorMessage = value);
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _loadCts, null, owner), owner))
                IsLoading = false;
            owner.Dispose();
        }
    }

    /// <summary>
    /// Whether the items held are <paramref name="args"/>'s complete section under the current
    /// access context, so Back can show them as they were instead of loading them again.
    /// </summary>
    public bool Holds(RecommendationSectionNavigationArgs args) => !_sectionDirty && Retains(args);

    /// <summary>A stale copy of this section can still stay mounted during a Back reread.</summary>
    public bool Retains(RecommendationSectionNavigationArgs args) =>
        args == _loadedArgs && _loadedContext is { } context && _recommendationsApi.IsCurrentContext(context);

    /// <summary>Resumes a held section without loading, so later changes refresh it while visible.</summary>
    public bool TryResume(RecommendationSectionNavigationArgs args)
    {
        if (!Holds(args)) return false;
        _currentArgs = args;
        return true;
    }

    /// <summary>Drops the held section before another one (or a fresh copy) loads.</summary>
    public void Reset()
    {
        CancelLoad();
        _loadedArgs = null;
        _loadedContext = null;
        _sectionDirty = false;
        Items.Clear();
        SetLocalizedMessage(nameof(ErrorMessage), () => null, value => ErrorMessage = value);
    }

    public void CancelLoad()
    {
        _currentArgs = null;
        Interlocked.Exchange(ref _loadCts, null)?.Cancel();
        IsLoading = false;
    }

    internal static string GetFallbackTitle(string kind, string? key) => RecommendationPresentation.FallbackTitle(kind, key);
}
