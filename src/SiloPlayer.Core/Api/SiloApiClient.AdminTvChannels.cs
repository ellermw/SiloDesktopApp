using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

/// <summary>
/// Transport of the administrator's Channels page. It has the bounds and the lease checks of the library administration transport, takes a
/// deadline of its own (a switch or a delete by filter runs up to 90 seconds on the server) and never sends a write twice.
/// </summary>
public partial class SiloApiClient
{
    internal Task<(string[] Ids, string? Validator)> ReadTvCollectionOrderAsync(MonitorAuthorityLease lease, string path, CancellationToken ct) =>
        AdminLibraryWithinDeadlineAsync(lease, ct, async token =>
        {
            using var response = await AdminTvChannelsExchangeAsync(lease, HttpMethod.Get, path, null, null, false, token).ConfigureAwait(false);
            var bytes = await AdminLibraryReadBoundedAsync(response.Content, lease, AdminLibraryJsonLimit, token).ConfigureAwait(false);
            lease.ThrowIfRetired();
            using var document = JsonDocument.Parse(bytes);
            var ids = document.RootElement.GetProperty("collection_ids").EnumerateArray()
                .Select(id => id.GetString() ?? throw new InvalidDataException("Missing collection id.")).ToArray();
            var tag = response.Headers.ETag;
            return (ids, tag is { IsWeak: false } && tag.Tag != "*" ? tag.Tag : null);
        }, TimeSpan.FromSeconds(30));

    /// <param name="mayRefresh">A request that writes nothing may refresh an expired access token and be sent again.</param>
    internal Task<T> AdminTvChannelsSendAsync<T>(MonitorAuthorityLease lease, HttpMethod method, string path, JsonObject? body = null,
        string? ifMatch = null, bool mayRefresh = false, int seconds = 30, CancellationToken ct = default) =>
        AdminLibraryWithinDeadlineAsync(lease, ct, async token =>
        {
            using var response = await AdminTvChannelsExchangeAsync(lease, method, path, body, ifMatch, mayRefresh, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NoContent) throw new InvalidDataException("The server answered without the expected channel administration body.");
            if (typeof(T) == typeof(AdminTvNumbering))
            {
                // A numbering includes displaced channels too (up to 200,000 restore entries).
                // Allow 2 KiB per change without buffering a second copy of the entire plan.
                const int limit = 200_000 * 2048;
                if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("Channel numbering response too large.");
                using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var bounded = new NumberingStream(source, lease, limit);
                return await JsonSerializer.DeserializeAsync<T>(bounded, JsonOptions, token).ConfigureAwait(false)
                    ?? throw new InvalidDataException("Empty channel numbering response.");
            }
            var bytes = await AdminLibraryReadBoundedAsync(response.Content, lease, AdminLibraryJsonLimit, token).ConfigureAwait(false);
            lease.ThrowIfRetired();
            return JsonSerializer.Deserialize<T>(bytes, JsonOptions) ?? throw new InvalidDataException("Empty channel administration response.");
        }, TimeSpan.FromSeconds(seconds));

    // The response owns the underlying stream. Enforce the bound even on chunked or decompressed bodies.
    private sealed class NumberingStream(Stream source, MonitorAuthorityLease lease, int remaining) : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await source.ReadAsync(buffer[..Math.Min(buffer.Length, remaining + 1)], cancellationToken).ConfigureAwait(false);
            lease.ThrowIfRetired();
            if (read > remaining) throw new InvalidDataException("Channel numbering response too large.");
            remaining -= read;
            return read;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    internal Task AdminTvChannelsSendNoContentAsync(MonitorAuthorityLease lease, HttpMethod method, string path, string? ifMatch,
        CancellationToken ct = default) => AdminLibraryWithinDeadlineAsync(lease, ct, async token =>
    {
        using var response = await AdminTvChannelsExchangeAsync(lease, method, path, null, ifMatch, false, token).ConfigureAwait(false);
        return true;
    });

    private async Task<HttpResponseMessage> AdminTvChannelsExchangeAsync(MonitorAuthorityLease lease, HttpMethod method, string path,
        JsonObject? body, string? ifMatch, bool mayRefresh, CancellationToken token)
    {
        lease.ThrowIfRetired();
        // A JsonObject travels as a JsonElement: the generic body path reflects on public properties and would send the node's own members.
        object? payload = null;
        if (body != null) { using var document = JsonDocument.Parse(body.ToJsonString()); payload = document.RootElement.Clone(); }
        using var request = CreateContextBoundRequest(lease.Context, method, path, payload);
        if (method == HttpMethod.Post && path == "/api/v2/admin/tv/channels")
            request.Options.Set(SiloHttpClientFactory.ReportConnectTimeout, true);
        if (ifMatch != null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        var response = await SendWithRetryAsync(request, token, allowTokenRefresh: method == HttpMethod.Get || mayRefresh).ConfigureAwait(false);
        try
        {
            lease.ThrowIfRetired();
            if (!response.IsSuccessStatusCode) await AdminLibraryThrowBoundedErrorAsync(response, request, lease, token).ConfigureAwait(false);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}
