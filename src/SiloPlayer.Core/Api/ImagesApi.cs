using SiloPlayer.Core.Models.Images;

namespace SiloPlayer.Core.Api;

public sealed class ImagesApi(SiloApiClient client)
{
    /// <summary>
    /// Reads GET /api/v2/images/capabilities and records whether this server takes slot widths. Returns the server the
    /// answer belongs to and what to keep for its next start. A server without the document (404, 405, 501) or that
    /// refuses it (403) gets no widths; any other failure throws and leaves what is known as it is.
    /// </summary>
    public async Task<(string Server, ArtworkLadders? Ladders)> ReadCapabilitiesAsync(CancellationToken ct = default)
    {
        var server = client.BaseUrl;
        ImageCapabilities? capabilities;
        try
        {
            capabilities = await client.SendRequestAsync<ImageCapabilities>(client.CaptureContext(), HttpMethod.Get,
                "/api/v2/images/capabilities", null, ct).ConfigureAwait(false);
        }
        catch (ApiException ex) when (ex.StatusCode is 403 or 404 or 405 or 501) { capabilities = null; }
        return (server, client.Artwork.SetCapabilities(server, capabilities));
    }
}
