using Microsoft.UI.Dispatching;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using System.Text.Json;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace SiloPlayer.Services;

public sealed class ThemeMusicService : IThemeAudioSink, IDisposable
{
    private const string EnabledKey = "ui.theme_music_enabled";
    private const string LoopKey = "ui.theme_music_loop";
    // Match the WebUI's effective-settings and theme capability freshness.
    private const long SettingsFreshMs = 5 * 60 * 1000;
    private const long CapabilityFreshMs = 60 * 1000;
    private readonly SiloApiClient _client;
    private readonly SettingsApi _settings;
    private readonly AuthService _auth;
    private readonly PlayerService _playback;
    private readonly ThemeMusicSession _session;
    private MediaPlayer? _audio;
    private IDisposable? _audioActivity;
    private CancellationTokenSource? _fade;
    private bool _stopImmediately;
    private DispatcherQueue? _dispatcher;
    private long _generation;
    private string? _detailOwner, _suppressedOwner;
    private (long Session, string Server, string? Profile) _authority;
    private long _settingsRevision;
    private sealed record ThemeSettings(ApiRequestContext Context, long Revision, long ReadAt, bool Enabled, bool Loop);
    private sealed record ThemeCapability(ApiRequestContext Context, long Revision, long ReadAt, Capability Value);
    private ThemeSettings? _cachedSettings;
    private ThemeCapability? _cachedCapability;
    public ThemeMusicService(SiloApiClient client, SettingsApi settings, AuthService auth, PlayerService playback)
    {
        _client = client; _settings = settings; _auth = auth; _playback = playback;
        _session = new(AuthorizeAsync, this); _authority = Authority();
        auth.UserChanged += AccountChanged; auth.LoggedOut += Stop;
        settings.LocalProfileSettingChanged += OnSettingChanged;
        playback.StateChanged += PlaybackChanged;
    }
    private (long, string, string?) Authority() => (_auth.SessionGeneration, _client.BaseUrl, _auth.SelectedProfileId);
    private void AccountChanged() { if (_authority != Authority()) { _authority = Authority(); Stop(); _session.ResetAuthority(); _detailOwner = _suppressedOwner = null; } }
    private void PlaybackChanged(PlayerState state) { if (state != PlayerState.Idle) Interrupt(); }
    private void OnSettingChanged(string key)
    {
        if (key is EnabledKey or LoopKey) Interlocked.Increment(ref _settingsRevision);
    }

    internal void ReceiveSettingChange(string channel, string eventName, JsonElement data)
    {
        if (channel != "user_settings" || eventName != "user_settings.changed" ||
            data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("key", out var key) ||
            key.ValueKind != JsonValueKind.String) return;
        if (data.TryGetProperty("profile_id", out var profile) && profile.ValueKind != JsonValueKind.Null &&
            (profile.ValueKind != JsonValueKind.String || profile.GetString() != _auth.SelectedProfileId)) return;
        OnSettingChanged(key.GetString()!);
    }

    public async Task SelectAsync(MediaItemDetail item, CancellationToken ct)
    {
        _dispatcher ??= DispatcherQueue.GetForCurrentThread();
        AccountChanged();
        _detailOwner = item.Themes?.OwnerId;
        if (_detailOwner != _suppressedOwner) _suppressedOwner = null;
        if (_detailOwner != null && _detailOwner == _suppressedOwner) return;
        var generation = ++_generation; var authority = Authority();
        if (_playback.State != PlayerState.Idle || item.Themes == null || string.IsNullOrEmpty(authority.Item3)) { Stop(); return; }
        var context = _client.CaptureContext();
        var revision = Volatile.Read(ref _settingsRevision);
        bool Current() => generation == _generation && authority == Authority() &&
            _client.IsCurrentContext(context) && revision == Volatile.Read(ref _settingsRevision) &&
            !ct.IsCancellationRequested;
        try
        {
            var prefs = _cachedSettings;
            if (prefs == null || prefs.Context != context || prefs.Revision != revision ||
                Environment.TickCount64 - prefs.ReadAt >= SettingsFreshMs)
            {
                var response = await _settings.GetEffectiveSettingsAsync(context, [EnabledKey, LoopKey], ct);
                if (!Current()) return;
                prefs = _cachedSettings = new(context, revision, Environment.TickCount64,
                    response.Settings.FirstOrDefault(s => s.Key == EnabledKey)?.EffectiveValue == "true",
                    response.Settings.FirstOrDefault(s => s.Key == LoopKey)?.EffectiveValue == "true");
            }
            if (!Current()) return;
            if (!prefs.Enabled) { Stop(); return; }
            var capability = _cachedCapability;
            if (capability == null || capability.Context != context || capability.Revision != revision ||
                Environment.TickCount64 - capability.ReadAt >= CapabilityFreshMs)
            {
                var response = await _client.SendRequestAsync<Capability>(context, HttpMethod.Get,
                    "/api/v2/catalog/themes/capabilities", null, ct);
                if (!Current()) return;
                capability = _cachedCapability = new(context, revision, Environment.TickCount64, response);
            }
            if (!Current()) return;
            if (capability.Value.State != "available" || capability.Value.Allowed == false) { Stop(); return; }
            using var loading = _playback.AcquireThemeMusicActivity();
            await _session.SelectAsync(item.Themes, prefs.Loop, ct);
        }
        catch (OperationCanceledException) { }
        catch { if (generation == _generation) Stop(); /* Optional audio errors never expose grants or block playback. */ }
    }
    private async Task<ThemeAudioGrant> AuthorizeAsync(string owner, string theme, CancellationToken ct)
    {
        var authority = Authority(); var context = _client.CaptureContext();
        var grant = await _client.SendRequestAsync<ThemeAudioGrant>(context, HttpMethod.Post,
            $"/api/v2/catalog/items/{Uri.EscapeDataString(owner)}/themes/{Uri.EscapeDataString(theme)}/playback",
            new { accepted_formats = new[] { new { container = "mp3", audio_codec = "mp3" }, new { container = "mp4", audio_codec = "aac" }, new { container = "m4a", audio_codec = "aac" } } }, ct);
        if (authority != Authority()) throw new OperationCanceledException("Theme owner changed.");
        var url = new Uri(new Uri(_client.BaseUrl.TrimEnd('/') + "/"), grant.Url);
        if (url.Scheme is not ("https" or "http") || url.UserInfo.Length != 0) throw new InvalidDataException("Invalid theme delivery.");
        grant.Url = url.AbsoluteUri; return grant;
    }
    public void Load(ThemeAudioGrant grant, bool loop)
    {
        // This optional player advertises only formats Windows decodes; the server converts others to AAC.
        StopAudio();
        _audioActivity = _playback.AcquireThemeMusicActivity();
        var player = _audio = new MediaPlayer { Volume = 0, IsLoopingEnabled = loop, IsVideoFrameServerEnabled = false };
        player.MediaEnded += (_, _) => _dispatcher?.TryEnqueue(async () =>
        {
            if (_audio != player || player.IsLoopingEnabled) return;
            using var loading = _playback.AcquireThemeMusicActivity();
            ReleaseAudioActivity();
            try { await _session.EndedAsync(); } catch { Stop(); }
        });
        player.MediaFailed += (_, _) => _dispatcher?.TryEnqueue(() => { if (_audio == player) Stop(); });
        player.Source = MediaSource.CreateFromUri(new Uri(grant.Url)); player.Play();
        _ = FadeAsync(player, .35);
    }
    public void Pause() { if (_audio is { } player) _ = FadeAsync(player, 0, () => { player.Pause(); ReleaseAudioActivity(); }); }
    public void SetLoop(bool loop) { if (_audio != null) _audio.IsLoopingEnabled = loop; }
    public void Resume()
    {
        if (_audio is not { } player) return;
        _audioActivity ??= _playback.AcquireThemeMusicActivity();
        player.Play();
        _ = FadeAsync(player, .35);
    }
    public void Suspend() { ++_generation; _session.Suspend(); }
    public void Interrupt() { if (_detailOwner != null) _suppressedOwner = _detailOwner; ++_generation; _stopImmediately = true; try { _session.Interrupt(); } finally { _stopImmediately = false; } }
    private void ReleaseAudioActivity() => Interlocked.Exchange(ref _audioActivity, null)?.Dispose();
    private void StopAudio()
    {
        _fade?.Cancel();
        var player = _audio;
        _audio = null;
        try { if (player != null) { player.Pause(); player.Source = null; player.Dispose(); } }
        finally { ReleaseAudioActivity(); }
    }
    void IThemeAudioSink.Stop()
    {
        if (_stopImmediately || _audio == null) { StopAudio(); return; }
        var player = _audio;
        _ = FadeAsync(player, 0, () => { if (_audio == player) StopAudio(); });
    }
    private async Task FadeAsync(MediaPlayer player, double target, Action? completed = null)
    {
        _fade?.Cancel(); _fade?.Dispose();
        var fade = _fade = new CancellationTokenSource();
        var ct = fade.Token;
        var start = player.Volume;
        try
        {
            for (var step = 1; step <= 12; step++)
            {
                await Task.Delay(25, ct);
                if (_audio != player || ct.IsCancellationRequested) return;
                player.Volume = Math.Clamp(start + (target - start) * step / 12, 0, 1);
            }
            completed?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch { if (_audio == player) StopAudio(); }
    }
    public void Stop() { ++_generation; _stopImmediately = true; try { _session.Stop(); } finally { _stopImmediately = false; } }
    public void Dispose()
    {
        _auth.UserChanged -= AccountChanged; _auth.LoggedOut -= Stop; _playback.StateChanged -= PlaybackChanged;
        _settings.LocalProfileSettingChanged -= OnSettingChanged;
        StopAudio(); _session.Dispose();
    }
    private sealed class Capability { public string State { get; set; } = ""; public bool? Allowed { get; set; } }
}
