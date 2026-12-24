using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Controls;

// The slide's title logo (official #5818). A slide shows its logo in place of its text heading when the profile's
// "title art" choice is on, the slide has a logo and the logo has not failed to load (HomeHeroTitle). An episode's
// logo is its series', so it shows only when the slide names its series (official #6545). Until the choice and the image are known the logo box is held empty, so the
// title does not flash one and swap to the other. The next slide's logo is fetched and decoded ahead.
public sealed partial class HeroCarousel
{
    private const string TitleArtKey = "ui.title_art";
    private SiloApiClient? _heroTitleClient;
    private AuthService? _heroTitleAuth;
    private ApiRequestContext? _heroTitleAuthority;
    // Keep the last confirmed choice separate from the fallback for a failed first read.
    private bool? _showTitleArt;
    private bool _titleArtReadFailed;
    private CancellationTokenSource? _titleArtRead;
    // Logos that failed to load; their slides keep the text title.
    private readonly HashSet<string> _failedLogos = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<BitmapImage?>> _logoTasks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BitmapImage> _logoBitmaps = new(StringComparer.Ordinal);
    private CancellationTokenSource? _logoCts;
    // The logo the current slide is waiting for or showing; a late answer for any other logo is dropped.
    private string? _wantedLogoKey;

    private static string LogoKey(MediaItem item) => item.ContentId + "\n" + item.LogoUrl;

    private string? UsableLogo(MediaItem? item)
        => item is null ? null : HomeHeroTitle.UsableLogoUrl(item.Type, item.LogoUrl, _failedLogos.Contains, item.SeriesTitle);

    private void ApplyCurrentHeroTitle()
    {
        if (_items != null && _currentIndex >= 0 && _currentIndex < _items.Count)
            ApplyHeroTitle(_items[_currentIndex]);
    }

    private void ApplyHeroTitle(MediaItem item)
    {
        if (_heroTitleClient is not { } client)
        {
            ShowTitleText();
            return;
        }
        var (request, authority) = UpdateHeroTitleContext(client);
        var show = _showTitleArt ?? (_titleArtReadFailed ? true : (bool?)null);
        var url = item.LogoUrl;
        var kind = HomeHeroTitle.Decide(show, item.Type, url, url != null && _failedLogos.Contains(url), item.SeriesTitle);

        switch (kind)
        {
            case HomeHeroTitleKind.Logo:
                var key = LogoKey(item);
                _wantedLogoKey = key;
                if (_logoBitmaps.TryGetValue(key, out var ready)) ShowLogo(ready);
                else
                {
                    ShowLogo(null);
                    if (!_logoTasks.ContainsKey(key)) _ = PrepareLogoAsync(client, authority, key, item.ContentId, url!);
                }
                break;
            case HomeHeroTitleKind.Reserved:
                _wantedLogoKey = null;
                ShowLogo(null);
                break;
            default:
                _wantedLogoKey = null;
                ShowTitleText();
                break;
        }
        PrefetchNextLogo(client, authority, show);
        if (kind == HomeHeroTitleKind.Reserved && _titleArtRead is null)
            _ = ReadTitleArtPreferenceAsync(client, request);
    }

    private void ShowTitleText()
    {
        HeroLogoImage.ClearValue(Image.SourceProperty);
        HeroLogoImage.Visibility = Visibility.Collapsed;
        HeroLogoBox.Visibility = Visibility.Collapsed;
        HeroTitleHost.ClearValue(FrameworkElement.HeightProperty);
        HeroTitleHost.ClearValue(UIElement.OpacityProperty);
        // 8 rather than 16 when the episode title follows the heading.
        HeroTitleHost.Margin = new Thickness(0, 0, 0, HasEpisodeTitle ? 8 : 16);
    }

    private void ShowLogo(BitmapImage? bitmap)
    {
        // The text title stays mounted, invisible and without height, as the slide's accessible name.
        HeroTitleHost.Height = 0;
        HeroTitleHost.Opacity = 0;
        HeroTitleHost.Margin = new Thickness(0);
        HeroLogoBox.Margin = new Thickness(0, 0, 0, HasEpisodeTitle ? 8 : 20);
        HeroLogoBox.Visibility = Visibility.Visible;
        if (bitmap is null)
        {
            HeroLogoImage.ClearValue(Image.SourceProperty);
            HeroLogoImage.Visibility = Visibility.Collapsed;
            return;
        }
        if (!ReferenceEquals(HeroLogoImage.Source, bitmap)) HeroLogoImage.Source = bitmap;
        HeroLogoImage.Visibility = Visibility.Visible;
    }

    /// <summary>The logo box is as high as the web's (80, 96 from sm, 112 from lg) and as wide as it, within the content column.</summary>
    private void SizeHeroLogoBox(double viewportWidth)
    {
        HeroLogoBox.Height = HomeHeroTitle.LogoBoxHeight(viewportWidth);
        HeroLogoBox.Width = Math.Max(0, Math.Min(HomeHeroTitle.LogoBoxMaxWidth(viewportWidth), HeroContent.MaxWidth));
        UpdateHeroLogoAlignment();
    }

    // The image keeps its own left-to-right flow so the logo is never mirrored; it sits at the start side.
    private void UpdateHeroLogoAlignment()
        => HeroLogoImage.HorizontalAlignment = FlowDirection == FlowDirection.RightToLeft
            ? HorizontalAlignment.Right : HorizontalAlignment.Left;

    private async Task PrepareLogoAsync(SiloApiClient client, ApiRequestContext authority, string key, string contentId, string url)
    {
        if (!_logoTasks.TryGetValue(key, out var task))
        {
            task = FetchLogoAsync(client, authority, contentId, url, (_logoCts ??= new CancellationTokenSource()).Token);
            _logoTasks[key] = task;
        }
        var bitmap = await task;
        // The slide moved on, the carousel was reset or the pool no longer holds this logo.
        if (!_logoTasks.TryGetValue(key, out var current) || !ReferenceEquals(current, task)) return;
        if (client.CaptureTransportStableContext().Authority != authority)
        {
            // Do not store an old result (including a failure) under the new authority.
            ApplyCurrentHeroTitle();
            return;
        }
        if (bitmap is null)
        {
            _logoTasks.Remove(key);
            _failedLogos.Add(url);
        }
        else _logoBitmaps[key] = bitmap;
        if (string.Equals(key, _wantedLogoKey, StringComparison.Ordinal)) ApplyCurrentHeroTitle();
    }

    private static async Task<BitmapImage?> FetchLogoAsync(SiloApiClient client, ApiRequestContext authority, string contentId, string url, CancellationToken ct)
    {
        try
        {
            var bytes = await App.Services.GetRequiredService<ImageService>().GetImageAsync(
                contentId, "logo", url, App.Services.GetRequiredService<HttpClient>(), ct);
            if (bytes is null || ct.IsCancellationRequested || client.CaptureTransportStableContext().Authority != authority) return null;
            var bitmap = new BitmapImage { DecodePixelWidth = 960, DecodePixelType = DecodePixelType.Logical };
            using var stream = new MemoryStream(bytes);
            await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
            return bitmap;
        }
        // A timeout is a failed logo. Intentional release removes the task before cancelling it.
        catch { return null; }
    }

    // The next slide's logo is fetched and decoded along with its backdrop, so its title is ready when the slide changes.
    private void PrefetchNextLogo(SiloApiClient client, ApiRequestContext authority, bool? show)
    {
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        if (show != false && _items is { Count: > 0 } items && _currentIndex >= 0 && _currentIndex < items.Count)
        {
            if (UsableLogo(items[_currentIndex]) is not null) wanted.Add(LogoKey(items[_currentIndex]));
            if (items.Count > 1 && show == true)
            {
                var next = items[(_currentIndex + 1) % items.Count];
                if (UsableLogo(next) is { } nextUrl)
                {
                    var key = LogoKey(next);
                    wanted.Add(key);
                    if (!_logoBitmaps.ContainsKey(key) && !_logoTasks.ContainsKey(key)) _ = PrepareLogoAsync(client, authority, key, next.ContentId, nextUrl);
                }
            }
        }
        foreach (var stale in _logoBitmaps.Keys.Where(key => !wanted.Contains(key)).ToList()) _logoBitmaps.Remove(stale);
        foreach (var stale in _logoTasks.Keys.Where(key => !wanted.Contains(key)).ToList()) _logoTasks.Remove(stale);
    }

    private (ApiRequestContext Request, ApiRequestContext Authority) UpdateHeroTitleContext(SiloApiClient client)
    {
        // A reconnect retires settings requests, not the on-screen title or its logo cache.
        var (request, authority) = client.CaptureTransportStableContext();
        if (_heroTitleAuthority != authority)
        {
            _heroTitleAuthority = authority;
            CancelTitleArtRead();
            _showTitleArt = null;
            _titleArtReadFailed = false;
            ReleaseHeroLogoLoads();
            _logoBitmaps.Clear();
            _failedLogos.Clear();
        }
        return (request, authority);
    }

    private async Task ReadTitleArtPreferenceAsync(SiloApiClient client, ApiRequestContext request)
    {
        CancelTitleArtRead();
        using var read = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _titleArtRead = read;
        bool? choice = null;
        try
        {
            var result = await App.Services.GetRequiredService<SettingsApi>()
                .GetContractEffectiveSettingsAsync(request, [TitleArtKey], ct: read.Token).WaitAsync(read.Token);
            choice = result.Settings.FirstOrDefault(setting => setting.Key == TitleArtKey)?.Value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            };
        }
        catch { /* A failed or timed-out refresh must not replace a confirmed choice. */ }
        if (!ReferenceEquals(_titleArtRead, read)) return;
        _titleArtRead = null;
        if (client.IsCurrentContext(request))
        {
            if (choice.HasValue) _showTitleArt = choice;
            // With no confirmed choice, use the contract default for display only until the next refresh.
            _titleArtReadFailed = !choice.HasValue;
        }
        // Reapply even after retirement so an initial read can restart in the current context.
        ApplyCurrentHeroTitle();
    }

    private void CancelTitleArtRead()
    {
        var read = _titleArtRead;
        _titleArtRead = null;
        try { read?.Cancel(); } catch { }
    }

    private void RefreshHeroTitleArt()
    {
        if (_heroTitleClient is not { } client) return;
        var (request, _) = UpdateHeroTitleContext(client);
        if (_showTitleArt is not null || _titleArtReadFailed || _titleArtRead is not null)
            _ = ReadTitleArtPreferenceAsync(client, request);
        ApplyCurrentHeroTitle();
    }

    private void OnTitleArtPreferenceChanged(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(RefreshHeroTitleArt);

    private void OnHeroTitleContextChanged()
        => DispatcherQueue.TryEnqueue(RefreshHeroTitleArt);

    private void AttachHeroTitleLogo()
    {
        _heroTitleClient = App.Services.GetRequiredService<SiloApiClient>();
        _heroTitleClient.ContextInvalidated += OnHeroTitleContextChanged;
        _heroTitleAuth = App.Services.GetService<AuthService>();
        if (_heroTitleAuth is not null) _heroTitleAuth.ProfileChanged += OnHeroTitleContextChanged;
        SettingsViewModel.TitleArtPreferenceChanged -= OnTitleArtPreferenceChanged;
        SettingsViewModel.TitleArtPreferenceChanged += OnTitleArtPreferenceChanged;
        // A cached Home hero can miss a change while unloaded. Keep its same-context choice visible during the read.
        RefreshHeroTitleArt();
    }

    private void DetachHeroTitleLogo()
    {
        SettingsViewModel.TitleArtPreferenceChanged -= OnTitleArtPreferenceChanged;
        if (_heroTitleClient is not null) _heroTitleClient.ContextInvalidated -= OnHeroTitleContextChanged;
        if (_heroTitleAuth is not null) _heroTitleAuth.ProfileChanged -= OnHeroTitleContextChanged;
        _heroTitleClient = null;
        _heroTitleAuth = null;
        CancelTitleArtRead();
        ReleaseHeroLogoLoads();
    }

    private void ReleaseHeroLogoLoads()
    {
        var loads = _logoCts;
        _logoCts = null;
        _logoTasks.Clear();
        _wantedLogoKey = null;
        try { loads?.Cancel(); } catch { }
        loads?.Dispose();
    }
}
