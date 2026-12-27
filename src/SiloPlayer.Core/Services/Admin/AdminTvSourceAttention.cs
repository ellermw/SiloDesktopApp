using SiloPlayer.Core.Models.Admin;
using Health = SiloPlayer.Core.Services.Admin.AdminTvSourceHealth;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// The sources and guide sources that need the administrator, for the sidebar's mark and the Dashboard's notice (WebUI <c>useLiveTvAttention</c>). It
/// reads once a minute while someone listens, and nothing while live channels are off or this server does not have them.
/// </summary>
public sealed class AdminTvSourceAttention : IAdminNavBadgeSource, IDisposable
{
    private readonly AdminTvSourcesStore _store;
    private readonly object _gate = new();
    private Action? _changed;
    private AdminTvSourcesFollow? _settings;
    private AdminTvSourcesFollow? _sources;
    private AdminTvSourcesFollow? _guides;
    private IReadOnlyList<DashboardHealthItem> _said = [];
    private bool _disposed;

    public AdminTvSourceAttention(AdminTvSourcesStore store) => _store = store;

    public AdminRoute Route => AdminRoute.TvSources;

    /// <summary>The mark, with how many sources need attention in words.</summary>
    public AdminNavBadge? Current => Items is { Count: > 0 } items ? new(AdminNavBadgeKind.Attention, items.Count, Text.Counted("live.attention.menu", items.Count)) : null;

    /// <summary>One entry a source, channel sources first. They come before the entries of the settings, and cannot be hidden.</summary>
    public IReadOnlyList<DashboardHealthItem> Items
    {
        get
        {
            if (_store.LiveOn != true) return [];
            var importDir = _store.Settings.Value?.ImportDir;
            return
            [
                .. (_store.Sources.Value ?? []).Select(source => Item(source, AdminTvSourcesLinks.Source(source.Id), importDir)).OfType<DashboardHealthItem>(),
                .. (_store.Guides.Value ?? []).Select(source => Item(source, AdminTvSourcesLinks.Guide(source.Id), importDir)).OfType<DashboardHealthItem>(),
            ];
        }
    }

    private static DashboardHealthItem? Item(AdminTvAnySource source, string href, string? importDir)
    {
        var (state, detail) = Health.Attention(source) switch
        {
            AdminTvAttention.Failing => (source.FailingSince is { } since ? Text.T("live.failing.since", ("when", Text.DateAndTime(since))) : Text.T("live.status.failed"),
                Health.FailureReason(source, importDir) ?? ""),
            AdminTvAttention.Held => (Text.T("live.attention.held"), Health.Held(source) is { } held ? Health.HeldText(held) : ""),
            AdminTvAttention.Lost => (Text.T("live.attention.lost"), Text.Counted("live.guide.lost", Health.LostListings(source))),
            _ => (null, ""),
        };
        return state == null ? null : new DashboardHealthItem("live-tv-" + href, source.Name, "warn", state, detail, DashboardText.T("web.admin.settings.health.action.fix"), null) { Href = href };
    }

    /// <summary>What needs attention changed. On any thread.</summary>
    public event Action? Changed
    {
        add
        {
            if (value == null) return;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var first = _changed == null;
                _changed += value;
                if (!first) return;
                _settings = _store.FollowSettings();
                _store.Settings.Changed += OnRead;
                _store.Sources.Changed += OnRead;
                _store.Guides.Changed += OnRead;
            }
            OnRead();
        }
        remove
        {
            lock (_gate)
            {
                _changed -= value;
                if (_changed == null) StopLocked();
            }
        }
    }

    private void OnRead()
    {
        Action? handler;
        lock (_gate)
        {
            if (_changed == null) return;
            if (_store.LiveOn == true)
            {
                _sources ??= _store.Sources.Follow(Again);
                _guides ??= _store.Guides.Follow(Again);
            }
            else StopListsLocked();
            var items = Items;
            if (items.SequenceEqual(_said)) return;
            _said = items;
            handler = _changed;
        }
        handler?.Invoke();

        // Less often than the Sources page: this is shown on every page of Admin.
        static TimeSpan? Again<T>(AdminTvSourcesRead<T> read) where T : class => read.IsMissing ? null : AdminTvSourcesStore.RetryEvery;
    }

    private void StopListsLocked()
    {
        _sources?.Dispose();
        _guides?.Dispose();
        _sources = _guides = null;
    }

    private void StopLocked()
    {
        StopListsLocked();
        _settings?.Dispose();
        _settings = null;
        _store.Settings.Changed -= OnRead;
        _store.Sources.Changed -= OnRead;
        _store.Guides.Changed -= OnRead;
        _said = [];
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _changed = null;
            StopLocked();
        }
    }
}
