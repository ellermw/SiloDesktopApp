using System.Diagnostics;
using System.Net;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

public partial class SiloApiClient
{
    /// <summary>The probe host's receipt header (dc-api.md "Probe Receipt").</summary>
    public const string ConnectionReceiptHeader = "Silo-Connection-Receipt";
    public const int MaxConnectionReceiptLength = 2048;

    public Task<PlaybackProbeResult?> MeasurePlaybackConnectionAsync(ApiIdentityContext owner,
        PlaybackCapabilityV3 capability, bool manual, string transport, CancellationToken ct)
        => MeasurePlaybackConnectionAsync(owner, capability, manual, transport, ct, mediaTransport: null, direct: null);

    /// <summary>
    /// Measures the connection. <paramref name="mediaTransport"/> (a leg of the paired test) adds the query parameter and records
    /// the probe host's receipt. A <c>direct</c> leg (<paramref name="direct"/>) keeps the API request on the regular path and
    /// reads the probe bytes through the gateway, only when the server sends them from the saved base URL; it follows no
    /// redirect there and never refreshes a token on it. A direct leg that the gateway did not serve throws
    /// <see cref="DirectProbeNotDirectException"/>.
    /// </summary>
    public async Task<PlaybackProbeResult?> MeasurePlaybackConnectionAsync(ApiIdentityContext owner,
        PlaybackCapabilityV3 capability, bool manual, string transport, CancellationToken ct, string? mediaTransport,
        Services.DirectConnections.DirectMediaSessionTransport? direct)
    {
        if (!capability.Features.Contains("connection_speed_v1") || string.IsNullOrEmpty(capability.BandwidthProbeUrl))
            throw new NotSupportedException("This server does not support connection speed tests.");
        var origin = new Uri(owner.BaseUrl.TrimEnd('/') + "/");
        var uri = new Uri(origin, capability.BandwidthProbeUrl);
        if (uri.Scheme != origin.Scheme || uri.Authority != origin.Authority)
            throw new InvalidDataException("The speed test must start on the connected server.");
        var meter = new ConnectionProbeMeter(manual, capability.BandwidthProbeTargetKbps);
        var path = uri.PathAndQuery + (string.IsNullOrEmpty(uri.Query) ? "?" : "&") + "size=" + meter.MaximumBytes;
        if (mediaTransport != null)
            path += "&media_transport=" + Uri.EscapeDataString(Services.DirectConnections.DirectMediaTransportValues.Normalize(mediaTransport));
        using var firstByte = CancellationTokenSource.CreateLinkedTokenSource(ct);
        firstByte.CancelAfter(TimeSpan.FromSeconds(10));
        using var directInvoker = direct == null ? null
            : new HttpMessageInvoker(direct.CreateHandler(new HttpClientHandler { AllowAutoRedirect = false }), disposeHandler: true);
        var opened = await OpenConnectionProbeAsync(owner, path, firstByte.Token, mediaTransport != null, direct, directInvoker)
            .ConfigureAwait(false);
        using var response = opened.Response;
        if (direct != null && !opened.Direct)
            throw new DirectProbeNotDirectException();
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retry = Math.Max(1, Math.Ceiling(response.Headers.RetryAfter?.Delta?.TotalSeconds ??
                (response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow)?.TotalSeconds ?? 30));
            throw new ApiException("rate_limited", $"Try again in {retry:0} {(retry == 1 ? "second" : "seconds")}", 429, retryAfterSeconds: retry);
        }
        response.EnsureSuccessStatusCode();
        string? receipt = null;
        if (mediaTransport != null && response.Headers.TryGetValues(ConnectionReceiptHeader, out var receipts) &&
            receipts.FirstOrDefault() is { Length: > 0 and <= MaxConnectionReceiptLength } value)
            receipt = value;
        using var body = await response.Content.ReadAsStreamAsync(firstByte.Token).ConfigureAwait(false);
        var buffer = new byte[64 * 1024];
        var read = await body.ReadAsync(buffer, firstByte.Token).ConfigureAwait(false);
        if (read == 0) return null;
        var began = Stopwatch.GetTimestamp(); meter.Add(0, read);
        using var transfer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        transfer.CancelAfter(meter.MaximumMs);
        try
        {
            while (!meter.Done)
            {
                read = await body.ReadAsync(buffer, transfer.Token).ConfigureAwait(false);
                var elapsed = Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                if (read == 0) { meter.Finish(elapsed, true); break; }
                meter.Add(elapsed, read);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && transfer.IsCancellationRequested)
        { meter.Finish(meter.MaximumMs); }
        ct.ThrowIfCancellationRequested();
        if (!IsCurrentIdentityContext(owner)) throw new OperationCanceledException("Connection owner changed.");
        if (meter.Result is { } result)
        {
            result.Transport = transport is "ethernet" or "wifi" or "cellular" ? transport : "other";
            result.MediaTransport = mediaTransport == null ? null
                : Services.DirectConnections.DirectMediaTransportValues.Normalize(mediaTransport);
            result.ConnectionReceipt = receipt;
            result.MeasuredDirect = opened.Direct;
        }
        return meter.Result;
    }

    private async Task<(HttpResponseMessage Response, bool Direct)> OpenConnectionProbeAsync(ApiIdentityContext owner, string path,
        CancellationToken ct, bool pairedTest = false, Services.DirectConnections.DirectMediaSessionTransport? direct = null,
        HttpMessageInvoker? directInvoker = null)
    {
        var target = new Uri(owner.BaseUrl.TrimEnd('/') + path);
        var savedBase = new Uri(owner.BaseUrl, UriKind.Absolute);
        var authenticationRetried = false;
        // The shared API transport intentionally refuses automatic redirects.
        // Only this probe follows the server's short-lived media URL, with no
        // account, profile, PIN or device identity copied to that media host.
        for (var hop = 0; ; hop++)
        {
            if (!IsCurrentIdentityContext(owner)) throw new OperationCanceledException("Connection owner changed.");
            // The paired test's media hop on the saved base URL: the direct leg reads it through the gateway (the API request
            // at hop 0 never does), and both legs name the device there so the host can return a receipt.
            var sameServerMedia = hop > 0 && pairedTest &&
                Services.DirectConnections.DirectMediaRoute.GatewayTarget(savedBase, HttpMethod.Get, target) != null;
            using var request = hop == 0
                ? CreateIdentityBoundRequest(owner, HttpMethod.Get, path, null, null)
                : new HttpRequestMessage(HttpMethod.Get, target);
            request.Headers.Remove("X-Profile-Token");
            if (sameServerMedia && DeviceId is { Length: > 0 } deviceId)
                request.Headers.TryAddWithoutValidation("X-Silo-Device-Id", deviceId);
            request.Version = _http.DefaultRequestVersion;
            request.VersionPolicy = _http.DefaultVersionPolicy;
            request.Headers.Accept.ParseAdd("application/octet-stream");
            request.Headers.CacheControl = new() { NoStore = true };
            if (sameServerMedia && directInvoker != null)
            {
                // No redirect is followed on the gateway path, and an answer it classifies as unavailable throws.
                var routed = await directInvoker.SendAsync(request, ct).ConfigureAwait(false);
                if (!IsCurrentIdentityContext(owner))
                { routed.Dispose(); throw new OperationCanceledException("Connection owner changed."); }
                return (routed, true);
            }
            // A direct leg whose bytes would not come from the saved base URL is not measured at all.
            if (hop > 0 && direct != null) throw new DirectProbeNotDirectException();
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!IsCurrentIdentityContext(owner))
            { response.Dispose(); throw new OperationCanceledException("Connection owner changed."); }
            if (hop == 0 && !authenticationRetried && response.StatusCode == HttpStatusCode.Unauthorized && _tokenRefresher != null)
            {
                authenticationRetried = true;
                response.Dispose();
                await _refreshLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (!IsCurrentIdentityContext(owner)) throw new OperationCanceledException("Connection owner changed.");
                    if (string.Equals(AccessToken, request.Headers.Authorization?.Parameter, StringComparison.Ordinal))
                        await _tokenRefresher(ct).ConfigureAwait(false);
                }
                finally { _refreshLock.Release(); }
                // Rebuild the account request so it keeps the fresh bearer but
                // still omits the PIN grant. Never refresh on the signed host.
                hop--; continue;
            }
            if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                return (response, false);
            var location = response.Headers.Location;
            response.Dispose();
            if (hop >= 5 || location == null || !Uri.TryCreate(target, location, out var next) ||
                next.Scheme is not ("http" or "https") || next.UserInfo.Length != 0 ||
                (target.Scheme == "https" && next.Scheme != "https"))
                throw new InvalidDataException("The speed test returned an unsafe or repeated redirect.");
            target = next;
        }
    }
}

/// <summary>The direct leg of the paired speed test was not served over the direct path, so it is not measured or posted.</summary>
public sealed class DirectProbeNotDirectException() : InvalidOperationException("The direct speed test was not served over the direct path.");
