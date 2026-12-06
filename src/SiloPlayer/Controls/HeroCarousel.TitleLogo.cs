using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Controls;

// The slide's title logo (official #5818). A slide shows its logo in place of its text title when the profile's
// "title art" choice is on, the slide has a logo, it is not an episode (its logo is its series') and the logo has
// not failed to load (HomeHeroTitle). Until the choice and the image are known the logo box is held empty, so the
// title does not flash one and swap to the other. The next slide's logo is fetched and decoded ahead.
public sealed partial class HeroCarousel
{
    private const string TitleArtKey = "ui.title_art";
    // Null while the profile's choice is still loading.
    private bool? _showTitleArt;
    private bool _titleArtReadInFlight;
    private long _titleArtRevision;
    // Logos that failed to load; their slides keep the text title.
    private readonly HashSet<string> _failedLogos = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<BitmapImage?>> _logoTasks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BitmapImage> _logoBitmaps = new(StringComparer.Ordinal);
    private CancellationTokenSource? _logoCts;
    // The logo the current slide is waiting for or showing; a late answer for any other logo is dropped.
    private string? _wantedLogoKey;

    private static string LogoKey(MediaItem item) => item.ContentId + "\n" + item.LogoUrl;

    private string? UsableLogo(MediaItem? item)
        => item is null ? null : HomeHeroTitle.UsableLogoUrl(item.Type, item.LogoUrl, _failedLogos.Contains);

    private void ApplyCurrentHeroTitle()
    {
        if (_items != null && _currentIndex >= 0 && _currentIndex < _items.Count)
            ApplyHeroTitle(_items[_currentIndex]);
    }

    private void ApplyHeroTitle(MediaItem item)
    {
        var url = item.LogoUrl;
        var kind = HomeHeroTitle.Decide(_showTitleArt, item.Type, url, url != null && _failedLogos.Contains(url));
        if (_showTitleArt is null && UsableLogo(item) is not null)
            _ = ReadTitleArtPreferenceAsync(force: false);

        switch (kind)
        {
            case HomeHeroTitleKind.Logo:
                var key = LogoKey(item);
                _wantedLogoKey = key;
                if (_logoBitmaps.TryGetValue(key, out var ready)) ShowLogo(ready);
                else
                {
                    ShowLogo(null);
                    if (!_logoTasks.ContainsKey(key)) _ = PrepareLogoAsync(key, item.ContentId, url!);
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
        PrefetchNextLogo();
    }

    private void ShowTitleText()
    {
        HeroLogoImage.ClearValue(Image.SourceProperty);
        HeroLogoImage.Visibility = Visibility.Collapsed;
        HeroLogoBox.Visibility = Visibility.Collapsed;
        HeroTitleHost.ClearValue(FrameworkElement.HeightProperty);
        HeroTitleHost.ClearValue(UIElement.OpacityProperty);
        HeroTitleHost.Margin = new Thickness(0, 0, 0, 16);
    }

    private void ShowLogo(BitmapImage? bitmap)
    {
        // The text title stays mounted, invisible and without height, as the slide's accessible name.
        HeroTitleHost.Height = 0;
        HeroTitleHost.Opacity = 0;
        HeroTitleHost.Margin = new Thickness(0);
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

    private async Task PrepareLogoAsync(string key, string contentId, string url)
    {
        if (!_logoTasks.TryGetValue(key, out var task))
        {
            task = FetchLogoAsync(contentId, url, (_logoCts ??= new CancellationTokenSource()).Token);
            _logoTasks[key] = task;
        }
        BitmapImage? bitmap;
        try { bitmap = await task; }
        catch (OperationCanceledException)
        {
            if (_logoTasks.TryGetValue(key, out var live) && ReferenceEquals(live, task)) _logoTasks.Remove(key);
            return;
        }
        // The slide moved on, the carousel was reset or the pool no longer holds this logo.
        if (!_logoTasks.TryGetValue(key, out var current) || !ReferenceEquals(current, task)) return;
        if (bitmap is null)
        {
            _logoTasks.Remove(key);
            _failedLogos.Add(url);
        }
        else _logoBitmaps[key] = bitmap;
        if (string.Equals(key, _wantedLogoKey, StringComparison.Ordinal)) ApplyCurrentHeroTitle();
    }

    private static async Task<BitmapImage?> FetchLogoAsync(string contentId, string url, CancellationToken ct)
    {
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var authority = client.CaptureContext();
        try
        {
            var bytes = await App.Services.GetRequiredService<ImageService>().GetImageAsync(
                contentId, "logo", url, App.Services.GetRequiredService<HttpClient>(), ct);
            if (ct.IsCancellationRequested || !client.IsCurrentContext(authority)) throw new OperationCanceledException(ct);
            if (bytes is null) return null;
            var bitmap = new BitmapImage { DecodePixelWidth = 960, DecodePixelType = DecodePixelType.Logical };
            using var stream = new MemoryStream(bytes);
            await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
            if (ct.IsCancellationRequested || !client.IsCurrentContext(authority)) throw new OperationCanceledException(ct);
            return bitmap;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    // The next slide's logo is fetched and decoded along with its backdrop, so its title is ready when the slide changes.
    private void PrefetchNextLogo()
    {
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        if (_showTitleArt != false && _items is { Count: > 0 } items && _currentIndex >= 0 && _currentIndex < items.Count)
        {
            if (UsableLogo(items[_currentIndex]) is not null) wanted.Add(LogoKey(items[_currentIndex]));
            if (items.Count > 1 && _showTitleArt == true)
            {
                var next = items[(_currentIndex + 1) % items.Count];
                if (UsableLogo(next) is { } nextUrl)
                {
                    var key = LogoKey(next);
                    wanted.Add(key);
                    if (!_logoBitmaps.ContainsKey(key) && !_logoTasks.ContainsKey(key)) _ = PrepareLogoAsync(key, next.ContentId, nextUrl);
                }
            }
        }
        foreach (var stale in _logoBitmaps.Keys.Where(key => !wanted.Contains(key)).ToList()) _logoBitmaps.Remove(stale);
        foreach (var stale in _logoTasks.Keys.Where(key => !wanted.Contains(key)).ToList()) _logoTasks.Remove(stale);
    }

    private async Task ReadTitleArtPreferenceAsync(bool force)
    {
        if (_titleArtReadInFlight && !force) return;
        var revision = ++_titleArtRevision;
        _titleArtReadInFlight = true;
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var authority = client.CaptureContext();
        var show = true;
        try
        {
            var result = await App.Services.GetRequiredService<SettingsApi>().GetEffectiveSettingsAsync([TitleArtKey]);
            var value = result.Settings.FirstOrDefault(setting => setting.Key == TitleArtKey)?.EffectiveValue;
            if (bool.TryParse(value, out var choice)) show = choice;
        }
        catch (OperationCanceledException)
        {
            if (revision == _titleArtRevision) _titleArtReadInFlight = false;
            return;
        }
        catch { /* A missing or failed read resolves to the published default: title art on. */ }
        if (revision != _titleArtRevision) return;
        _titleArtReadInFlight = false;
        if (!client.IsCurrentContext(authority)) return;
        _showTitleArt = show;
        ApplyCurrentHeroTitle();
    }

    private void OnTitleArtPreferenceChanged(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(() => { if (IsLoaded) _ = ReadTitleArtPreferenceAsync(force: true); });

    private void AttachHeroTitleLogo()
    {
        SettingsViewModel.TitleArtPreferenceChanged -= OnTitleArtPreferenceChanged;
        SettingsViewModel.TitleArtPreferenceChanged += OnTitleArtPreferenceChanged;
        ApplyCurrentHeroTitle();
    }

    private void DetachHeroTitleLogo()
    {
        SettingsViewModel.TitleArtPreferenceChanged -= OnTitleArtPreferenceChanged;
        ReleaseHeroLogoLoads();
    }

    private void ReleaseHeroLogoLoads()
    {
        try { _logoCts?.Cancel(); } catch { }
        _logoCts = null;
        _logoTasks.Clear();
        _wantedLogoKey = null;
    }
}
