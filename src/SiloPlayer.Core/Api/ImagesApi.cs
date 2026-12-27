using SiloPlayer.Core.Models.Images;

namespace SiloPlayer.Core.Api;

public sealed class ImagesApi(SiloApiClient client)
{
    /// <summary>
    /// Reads GET /api/v2/images/capabilities and records whether this server takes slot widths. Returns the server the
    /// answer belongs to and what to keep for its next start. A server without the document (404, 405, 501) or that
    /// refuses it (403) gets no widths; any other failure throws and leaves what is known as it is.
    /// </summary>
    public Task<(string Server, ArtworkLadders? Ladders)> ReadCapabilitiesAsync(CancellationToken ct = default)
        => ReadCapabilitiesAsync(client.CaptureContext(), ct);

    private async Task<(string Server, ArtworkLadders? Ladders)> ReadCapabilitiesAsync(ApiRequestContext owner, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            ImageCapabilities? capabilities;
            try
            {
                capabilities = await client.SendRequestAsync<ImageCapabilities>(owner, HttpMethod.Get,
                    "/api/v2/images/capabilities", null, ct).ConfigureAwait(false);
            }
            catch (ApiException ex) when (ex.StatusCode is 403 or 404 or 405 or 501) { capabilities = null; }
            catch (Exception ex) when (attempt == 0 && !ct.IsCancellationRequested && client.IsCurrentContext(owner) &&
                ex is HttpRequestException or IOException or TimeoutException or OperationCanceledException or ApiException { StatusCode: >= 500 and <= 599 })
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
                continue;
            }
            ct.ThrowIfCancellationRequested();
            if (!client.IsCurrentContext(owner)) throw new OperationCanceledException("Image capability owner changed.", ct);
            return (owner.BaseUrl, client.Artwork.SetCapabilities(owner.BaseUrl, capabilities));
        }
    }

    internal async Task RefreshAfterRejectionAsync(ApiRequestContext owner)
    {
        try { await ReadCapabilitiesAsync(owner, CancellationToken.None).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Services.LocalLog.AppendException("catalog_errors.txt", ex, "artwork_widths_refresh"); }
    }
}
