using Microsoft.UI.Dispatching;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// What every data tab of the Insights page does the same way (official <c>use*Tab</c> + <c>insightRefreshProps</c>): reads only while it is
/// the mounted tab, under the visit's lease; shows a skeleton until the first answer, the load error (with Retry)
/// when there is none, and otherwise the result. A result for another window stays on screen while a new one loads, with its links
/// disabled and a sweep along its top edge; a failed Refresh keeps the last result and says so. A tab belongs to one authority lease: when
/// the account, server or profile changes the page drops the tab and builds a new one, so nothing is shown from the previous identity.
/// </summary>
internal abstract class AdminInsightsTabBase<T> : IAdminInsightsTabContent, IDisposable where T : class
{
    private readonly StackPanel _view = new();
    private readonly Border _refreshNotice = new() { Visibility = Visibility.Collapsed, Margin = new(0, 0, 0, 20) };
    private readonly AdminInsightsResultHost _host = new();
    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();
    private readonly MonitorAuthorityLease? _lease;
    private readonly AdminInsightsReader<T>? _reader;
    private Task _currentRead = Task.CompletedTask;
    private int _navigation;
    private AdminInsightsFilterState? _filters;
    private (object?, bool, bool, object?, object?, AdminInsightsFilterState?, object?, bool) _rendered;
    private bool _renderQueued;
    private bool _disposed;

    protected AdminInsightsTabBase(AdminInsightsPage page)
    {
        Page = page;
        // Keep the notice beside the result host: a tab can reuse a body that is already parented there.
        _view.Children.Add(_refreshNotice);
        _view.Children.Add(_host);
        (_lease, _reader) = page.GetTabReader<T>();
        if (_reader != null) _reader.Changed += OnReaderChanged;
    }

    protected AdminInsightsPage Page { get; }
    public FrameworkElement View => _view;
    protected AdminInsightsFilterState Filters => _filters ?? Page.Filters;

    /// <summary>The result is a placeholder for another window, not the requested data.</summary>
    protected bool IsPlaceholder { get; private set; }

    /// <summary>A read is on its way, a re-read of the result on screen included. Drawn again for it only where <see cref="ShowsFetching"/>.</summary>
    protected bool IsFetching { get; private set; }

    /// <summary>The body changes while a read is on its way (the Problems pagers take no press).</summary>
    protected virtual bool ShowsFetching => false;

    /// <summary>The last re-read of the result on screen failed; the result is kept.</summary>
    protected Exception? RefreshError { get; private set; }

    /// <summary>The tab draws <see cref="RefreshError"/> itself, so the notice above it stays away.</summary>
    protected virtual bool DrawsRefreshError => false;

    /// <summary>The result already held for a key, or null.</summary>
    protected T? CachedResult(string key) => _reader?.Cached(key);

    /// <summary>Check the live reader, since a click can precede the queued render of a replacement read.</summary>
    protected bool CanPage(T data) => !_disposed && _reader?.View is { IsFetching: false, IsPlaceholder: false } view && ReferenceEquals(view.Data, data);

    /// <summary>Retry after a failed re-read: reads the current key again, however fresh its last attempt is.</summary>
    protected void ReadAgain() => _ = Request(force: true);

    /// <summary>Everything this read depends on except the authority: the same key is the same result.</summary>
    protected abstract string KeyFor(AdminInsightsFilterState filters);
    protected abstract Task<T> LoadAsync(MonitorAuthorityLease lease, AdminInsightsFilterState filters, bool refresh, CancellationToken ct);
    protected abstract FrameworkElement BuildBody(T data, AdminInsightsFilterState filters);
    protected abstract FrameworkElement BuildSkeleton();

    /// <summary>What the body shows of the location beyond the page's filters (the Problems grouping and filters); a change draws it again.</summary>
    protected virtual object? OwnState => null;

    /// <summary>A read ended in failure, with or without an earlier result to keep on screen.</summary>
    protected virtual void OnReadFailed() { }

    /// <summary>
    /// The load error of a first read that failed. A tab whose controls must stay on screen to recover (People keeps its search box) draws
    /// its own around the error; everything else shows the section error in place of the tab.
    /// </summary>
    protected virtual FrameworkElement BuildError(Exception error, Action retry) => AdminInsightsUi.SectionError(error.Message, retry);

    /// <summary>A link or click that opens something from a result, ignored while the result is only a placeholder for the previous window.</summary>
    protected Action? Guarded(Action? action) => action == null ? null : () => { if (!IsPlaceholder) action(); };

    public void ApplyFilters(AdminInsightsFilterState filters)
    {
        if (_disposed) return;
        _filters = filters;
        _ = Request(force: false);
        Render();
    }

    public Task RefreshAsync()
    {
        if (!_disposed) OnRefreshing();
        if (!_disposed) _reader?.Invalidate();
        return Request(force: true);
    }

    private Task Request(bool force)
    {
        if (_disposed || _reader == null || _lease == null || _filters == null) return Task.CompletedTask;
        var filters = _filters;
        var refresh = Page.RefreshGate?.ShouldRefresh ?? false;
        string key;
        Func<CancellationToken, Task<T>> load;
        try
        {
            key = KeyFor(filters);
            load = CreateLoad(_lease, filters, refresh);
        }
        catch (ArgumentException error)
        {
            key = "invalid:" + error.Message;
            load = _ => Task.FromException<T>(error);
        }
        // Returning to a previous key can reuse its in-flight task, but not its pending click.
        if (key != _reader.Key) _navigation++;
        return _currentRead = _reader.Request(key, load, force);
    }

    /// <summary>Wait before leaving the tab: navigation disposes its reader. Only the latest click on the same read can proceed.</summary>
    protected async Task NavigateFromResultAsync(Action<MonitorAuthorityLease, T?> navigate)
    {
        var navigation = ++_navigation;
        var read = _currentRead;
        await read;
        if (_disposed || navigation != _navigation || read != _currentRead || _lease is not { IsCurrent: true } ||
            _reader?.View is not { IsPlaceholder: false } view) return;
        navigate(_lease, view.Data);
    }

    /// <summary>A choice the tab itself owns (the Titles ranking) changed what it reads: read it and draw it again.</summary>
    protected void Reload()
    {
        _rendered = default;
        _ = Request(force: false);
        Render();
    }

    /// <summary>
    /// The read for the key just made. It may start later, behind another one, so a tab whose key holds more than the filters takes
    /// what it needs here.
    /// </summary>
    protected virtual Func<CancellationToken, Task<T>> CreateLoad(MonitorAuthorityLease lease, AdminInsightsFilterState filters, bool refresh)
        => ct => LoadAsync(lease, filters, refresh, ct);

    /// <summary>Refresh was pressed, before the read it starts.</summary>
    protected virtual void OnRefreshing() { }

    /// <summary>Re-draws from the current state.</summary>
    protected void Redraw()
    {
        _rendered = default;
        Render();
    }

    private void OnReaderChanged()
    {
        if (_renderQueued || _disposed) return;
        _renderQueued = true;
        _dispatcher.TryEnqueue(() =>
        {
            _renderQueued = false;
            Render();
        });
    }

    private void Render()
    {
        if (_disposed || _filters == null) return;
        var filters = _filters;
        var view = _reader?.View ?? AdminInsightsReadView<T>.Idle;
        var signature = ((object?)view.Data, view.IsPlaceholder, view.IsLoading, (object?)view.Error, (object?)view.RefreshError, (AdminInsightsFilterState?)filters, OwnState, ShowsFetching && view.IsFetching);
        if (_rendered.Equals(signature)) return;
        _rendered = signature;
        IsPlaceholder = view.IsPlaceholder;
        IsFetching = view.IsFetching;
        RefreshError = view.RefreshError;
        if (!view.IsFetching && (view.Error ?? view.RefreshError) != null) OnReadFailed();
        _refreshNotice.Child = !DrawsRefreshError && view.RefreshError is { } refreshError
            ? AdminInsightsUi.Notice(AdminInsightsText.T("web.admin.insights.loadError") + " " + refreshError.Message)
            : null;
        _refreshNotice.Visibility = _refreshNotice.Child == null ? Visibility.Collapsed : Visibility.Visible;
        if (view.Data is { } data)
        {
            var body = BuildBody(data, filters);
            _host.SetResult(body, AdminInsightsLayout.Links(body));
            _host.SetRefreshing(view.IsPlaceholder);
        }
        else if (view.ShowsError)
        {
            _host.SetResult(BuildError(view.Error!, () => _ = Request(force: true)));
        }
        else
        {
            _host.SetResult(BuildSkeleton());
        }
    }

    protected virtual void OnDisposed() { }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        OnDisposed();
        if (_reader != null)
        {
            _reader.Changed -= OnReaderChanged;
            _reader.Suspend();
        }
    }
}
