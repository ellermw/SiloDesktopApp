using SiloPlayer.Core.Models.Requests;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

// A person's titles outside the library (official #6929). A server without the routes answers 404, and the person page
// then looks as it did before.
public partial class PeopleApi
{
    // The web keeps the capability for its query default, two minutes.
    private static readonly TimeSpan MissingCapabilityLifetime = TimeSpan.FromMinutes(2);
    internal TimeProvider MissingTitlesClock { get; set; } = TimeProvider.System;
    private readonly object _missingGate = new();
    private (RequestDiscoveryOwner Owner, bool CanList, long ReadAt)? _missingCapability;
    private (RequestDiscoveryOwner Owner, Task<bool> Read)? _missingCapabilityFlight;
    private int _missingCapabilityGeneration;
    private PersonMissingTitlesCache? _missingTitles;

    /// <summary>The lists read lately, shared by every person page as the web's query cache is.</summary>
    public PersonMissingTitlesCache MissingTitles => LazyInitializer.EnsureInitialized(ref _missingTitles, () => new(MissingTitlesClock));

    /// <summary>The account, profile and access a list or a capability answer belongs to. A reconnect keeps it.</summary>
    public RequestDiscoveryOwner CaptureMissingTitlesOwner()
        => new(client.CaptureIdentityContext(), client.CaptureContext().AccessGeneration);

    public bool IsCurrentMissingTitlesOwner(RequestDiscoveryOwner owner) => owner == CaptureMissingTitlesOwner();

    /// <summary>The last answer read for this viewer, however old, or null before the first one. The page lays itself
    /// out by it so nothing moves when a newer answer arrives.</summary>
    public bool? KnownCanListMissingTitles
    {
        get
        {
            var owner = CaptureMissingTitlesOwner();
            lock (_missingGate) return _missingCapability is { } known && known.Owner == owner ? known.CanList : null;
        }
    }

    /// <summary>Whether this viewer can list titles outside the library. A read that fails means no, unless this viewer
    /// was told before; callers that ask at the same time share one read.</summary>
    public Task<bool> CanListMissingTitlesAsync(CancellationToken ct = default)
    {
        var owner = CaptureMissingTitlesOwner();
        TaskCompletionSource<bool> result;
        int generation;
        lock (_missingGate)
        {
            if (_missingCapability is { } known && known.Owner == owner
                && MissingTitlesClock.GetElapsedTime(known.ReadAt) < MissingCapabilityLifetime) return Task.FromResult(known.CanList);
            if (_missingCapabilityFlight is { } flight && flight.Owner == owner) return flight.Read.WaitAsync(ct);
            result = new(TaskCreationOptions.RunContinuationsAsynchronously);
            generation = _missingCapabilityGeneration;
            _missingCapabilityFlight = (owner, result.Task);
        }
        _ = ReadMissingCapabilityAsync(owner, generation, result);
        return result.Task.WaitAsync(ct);
    }

    /// <summary>Forgets the answer, after the list was refused or the person page is read again.</summary>
    public void InvalidateMissingTitlesCapability()
    {
        lock (_missingGate)
        {
            _missingCapabilityGeneration++;
            _missingCapability = null;
            _missingCapabilityFlight = null;
        }
    }

    private async Task ReadMissingCapabilityAsync(RequestDiscoveryOwner owner, int generation, TaskCompletionSource<bool> result)
    {
        var canList = false;
        var answered = false;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var capability = await client.SendRequestAsync<PersonMissingTitlesCapability>(client.CaptureContext(), HttpMethod.Get,
                "/api/v2/capabilities/person-missing-titles", null, deadline.Token).ConfigureAwait(false);
            canList = capability.CanList;
            answered = true;
        }
        // The server does not have the feature: that is an answer, kept like any other.
        catch (ApiException ex) when (ex.StatusCode is 404 or 405 or 501) { answered = true; }
        // Unreadable now: the next person page asks again.
        catch (Exception) { }
        lock (_missingGate)
        {
            // A failed reread keeps what this viewer was last told, as the web keeps a query's data.
            if (!answered) canList = _missingCapability is { } known && known.Owner == owner && known.CanList;
            if (generation == _missingCapabilityGeneration)
            {
                _missingCapabilityFlight = null;
                if (answered && IsCurrentMissingTitlesOwner(owner))
                    _missingCapability = (owner, canList, MissingTitlesClock.GetTimestamp());
            }
        }
        result.TrySetResult(canList);
    }

    /// <summary>One page of the titles, newest first. <paramref name="mediaType"/> is "movie", "series" or null for both.</summary>
    public Task<PersonMissingTitlesResponse> GetMissingTitlesAsync(string id, string? mediaType, string? cursor, CancellationToken ct = default)
    {
        var query = new List<string>(2);
        if (mediaType is "movie" or "series") query.Add("media_type=" + mediaType);
        if (!string.IsNullOrEmpty(cursor)) query.Add("cursor=" + Uri.EscapeDataString(cursor));
        var path = $"/api/v2/catalog/people/{Uri.EscapeDataString(id)}/missing-titles";
        return client.GetAsync<PersonMissingTitlesResponse>(query.Count == 0 ? path : path + "?" + string.Join("&", query), ct);
    }
}
