using System.Globalization;
using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Services;

/// <summary>Server-owned appearance. Only supported literal colors cross into the native UI.</summary>
public sealed class SharedAppearanceState(SettingsApi api)
{
    private long _revision;
    private Task? _inFlight;
    private ApiRequestContext? _context;
    private DateTimeOffset? _lastRefresh;
    public IReadOnlyDictionary<string, string> Colors { get; private set; } = new Dictionary<string, string>();
    public event Action? Changed;

    public void Reset()
    {
        _revision++;
        _context = null;
        _lastRefresh = null;
        Colors = new Dictionary<string, string>();
        Changed?.Invoke();
    }

    public Task<ServerBrandingResponse?> RefreshAsync(CancellationToken ct = default)
    {
        var read = RefreshCoreAsync(ct);
        _inFlight = read;
        return read;
    }

    private async Task<ServerBrandingResponse?> RefreshCoreAsync(CancellationToken ct)
    {
        var context = api.CaptureAppearanceContext();
        if (_context != context) Reset();
        _context = context;
        var revision = ++_revision;
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(context.BaseUrl)) return null;
        try
        {
            var document = await api.GetServerBrandingAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (revision != _revision) return null;
            if (!api.IsAppearanceContextCurrent(context)) { Reset(); return null; }
            _lastRefresh = DateTimeOffset.UtcNow;
            Colors = AccentColors(document.AccentColor);
            Changed?.Invoke();
            return revision == _revision && api.IsAppearanceContextCurrent(context) ? document : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            if (revision != _revision) return null;
            Colors = new Dictionary<string, string>();
            _lastRefresh = DateTimeOffset.UtcNow;
            Changed?.Invoke();
            return null;
        }
    }

    public Task RefreshIfStaleAsync(CancellationToken ct = default)
        => _context == api.CaptureAppearanceContext() && _inFlight is { IsCompleted: false }
            ? _inFlight
            : _context != api.CaptureAppearanceContext() || _lastRefresh is null ||
           DateTimeOffset.UtcNow - _lastRefresh >= TimeSpan.FromMinutes(1)
            ? RefreshAsync(ct) : Task.CompletedTask;
    // Branding is the only public appearance override. CSS, font and arbitrary token overrides are retired.
    private static IReadOnlyDictionary<string, string> AccentColors(string? accent)
    {
        var colors = new Dictionary<string, string>(StringComparer.Ordinal);
        var value = accent?.Trim();
        if (value == null || !value.StartsWith('#') || value.Length is not (4 or 7) || !value[1..].All(Uri.IsHexDigit)) return colors;
        var hex = value[1..].ToUpperInvariant();
        if (hex.Length == 3) hex = string.Concat(hex.Select(c => new string(c, 2)));
        var normalized = "#" + hex;
        colors["primary"] = colors["sidebar-primary"] = normalized;
        // Marks (borders, the focus ring, selected-state outlines) use the accent lightened to 3:1 on Cinema Dark's lightest surface (official #5729); fills keep the stored accent.
        if (AccentMarks.Derive(normalized) is { } marks)
        {
            colors["ring"] = colors["primary-mark"] = marks.Mark;
            colors["primary-mark-high-contrast"] = marks.MarkHighContrast;
            // Text and icons in the accent use the 4.5:1 reading (official --primary-text).
            colors["primary-text"] = marks.Text;
            colors["primary-text-high-contrast"] = marks.TextHighContrast;
        }
        static double Luminance(int rgb)
        {
            static double Channel(int c) => c / 255d <= .04045 ? c / 255d / 12.92 : Math.Pow((c / 255d + .055) / 1.055, 2.4);
            return .2126 * Channel((rgb >> 16) & 255) + .7152 * Channel((rgb >> 8) & 255) + .0722 * Channel(rgb & 255);
        }
        var luminance = Luminance(int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        var dark = Luminance(0x141417);
        if (1.05 / (luminance + .05) > (luminance + .05) / (dark + .05))
            colors["primary-foreground"] = colors["sidebar-primary-foreground"] = "#FFFFFF";
        return colors;
    }
}
