using System.Net;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>The Live access card's behaviour, after the official <c>TvAllowancesCard.test.tsx</c> and <c>accessQueries.test.tsx</c> (8050e7785).</summary>
public sealed class AdminTvAllowancesTests
{
    private const string GroupPath = "/api/v2/admin/tv/access/groups/2";
    private const string UserPath = "/api/v2/admin/tv/access/users/7";

    private static AdminTvAccessItem All => new(new() { Kind = "all" });
    private static AdminTvAccessItem Source(string id, string name = "Antenna") => new(new() { Kind = "source", SourceId = id }, name);
    private static AdminTvAccessItem Collection(string id, string name) => new(new() { Kind = "collection", CollectionId = id }, null, name);

    [Fact]
    public async Task EachAddOrRemoveIsSavedAtOnceAsTheWholeSetWithTheValidatorItLastHad()
    {
        using var h = new Harness();
        using var card = h.Card(AdminTvAccessSubjectRef.Group("2"));
        var saved = 0;
        card.Saved += () => saved++;
        await card.LoadAsync();

        await card.AddAsync(Source("10"));
        await card.AddAsync(Collection("3", "Kids"));
        await card.RemoveAsync(Source("10").Key);

        Assert.Equal(3, h.Server.Puts.Count);
        Assert.Equal(["\"v1\"", "\"v2\"", "\"v3\""], h.Server.Puts.Select(put => put.IfMatch));
        Assert.Equal("""{"allowances":[{"kind":"source","source_id":"10"}]}""", h.Server.Puts[0].Body);
        Assert.Equal("""{"allowances":[{"kind":"source","source_id":"10"},{"kind":"collection","collection_id":"3"}]}""", h.Server.Puts[1].Body);
        Assert.Equal("""{"allowances":[{"kind":"collection","collection_id":"3"}]}""", h.Server.Puts[2].Body);
        Assert.Equal(3, saved);
        Assert.False(card.Dirty);
        Assert.False(card.Saving);
        Assert.Null(card.SaveError);
        Assert.Equal(["Collection: Kids"], card.Items.Select(item => item.Describe()));
    }

    [Fact]
    public async Task AChangeMadeElsewhereIsReadAndThisAdminsChangesAreLaidOverIt()
    {
        using var h = new Harness();
        h.Server.Set(GroupPath, Entry("source", "10", name: "Antenna"), Entry("source", "11", name: "Cable"));
        using var card = h.Card(AdminTvAccessSubjectRef.Group("2"));
        await card.LoadAsync();
        // Another admin takes Cable away and gives all channels.
        h.Server.Set(GroupPath, Entry("source", "10", name: "Antenna"), Entry("all"));

        await card.AddAsync(Collection("3", "Kids"));

        Assert.True(card.Dirty);
        Assert.True(card.Unsaved);
        Assert.Equal(["All channels in Antenna", "Collection: Kids", "All channels"], card.Items.Select(item => item.Describe()));
        Assert.Equal(["All channels in Cable", "All channels"], card.Reloaded!.Updated);
        Assert.Equal(["Collection: Kids"], card.Reloaded.Kept);
        Assert.Empty(card.Reloaded.Overwrites);
        Assert.Single(h.Server.Puts);

        Assert.True(await card.SaveAsync());

        Assert.Equal("\"v2\"", h.Server.Puts[1].IfMatch);
        Assert.False(card.Dirty);
        Assert.Null(card.Reloaded);
        Assert.False(card.Unsaved);
    }

    [Fact]
    public async Task ARemovalOfAGrantThatWasRenewedElsewhereIsSaidToOverwriteIt()
    {
        using var h = new Harness();
        h.Server.Set(GroupPath, Entry("source", "10", name: "Antenna", grantedAt: "2026-12-01T00:00:00Z"));
        using var card = h.Card(AdminTvAccessSubjectRef.Group("2"));
        await card.LoadAsync();
        h.Server.Set(GroupPath, Entry("source", "10", name: "Antenna", grantedAt: "2026-12-20T00:00:00Z"));

        await card.RemoveAsync(Source("10").Key);

        Assert.Equal(["All channels in Antenna"], card.Reloaded!.Kept);
        Assert.Equal(["All channels in Antenna"], card.Reloaded.Overwrites);
        Assert.True(card.Dirty);
    }

    [Fact]
    public async Task TheSameChangeMadeElsewhereLeavesNothingToSave()
    {
        using var h = new Harness();
        using var card = h.Card(AdminTvAccessSubjectRef.Group("2"));
        await card.LoadAsync();
        h.Server.Set(GroupPath, Entry("all"));

        await card.AddAsync(All);

        Assert.False(card.Dirty);
        Assert.False(card.Unsaved);
        Assert.NotNull(card.Reloaded);
    }

    [Fact]
    public async Task AFailedReReadIsSaidCanBeTriedAgainAndBlocksSaving()
    {
        using var h = new Harness();
        using var card = h.Card(AdminTvAccessSubjectRef.Group("2"));
        await card.LoadAsync();
        h.Server.Set(GroupPath, Entry("source", "11", name: "Cable"));
        h.Server.ReadFailures = 1;

        await card.AddAsync(All);

        Assert.Equal("Could not load the latest permissions.", card.ReloadError);
        Assert.True(card.NeedsReadback);
        card.Discard();
        await card.RemoveAsync(All.Key);
        Assert.Single(card.Items);
        Assert.True(card.Dirty);
        Assert.False(await card.SaveAsync());
        Assert.Single(h.Server.Puts);

        await card.RetryReloadAsync();

        Assert.Null(card.ReloadError);
        Assert.Equal(["All channels", "All channels in Cable"], card.Items.Select(item => item.Describe()));
        Assert.True(await card.SaveAsync());
    }

    [Fact]
    public async Task AMergedSetOverTheLimitSavesOnlyOnceItIsTrimmed()
    {
        using var h = new Harness();
        using var card = h.Card(AdminTvAccessSubjectRef.Group("2"));
        await card.LoadAsync();
        h.Server.Set(GroupPath, Enumerable.Range(0, AdminTvAllowances.Limit).Select(i => Entry("source", "s" + i)).ToArray());

        await card.AddAsync(All);

        Assert.Equal(201, card.Items.Count);
        Assert.True(card.OverCap);
        Assert.False(await card.SaveAsync());

        // Taking one away again brings the set within the limit, and that is saved at once.
        await card.RemoveAsync(Source("s0").Key);

        Assert.False(card.OverCap);
        Assert.False(card.Dirty);
        Assert.Equal(2, h.Server.Puts.Count);
    }

    [Fact]
    public async Task TrimmingAnOverCapDraftPublishesEvenWhenStillTooLarge()
    {
        using var h = new Harness();
        using var card = h.Card(AdminTvAccessSubjectRef.Group("2"));
        await card.LoadAsync();
        h.Server.PutProblem = (422, "{}");
        await card.AddAsync(All);
        h.Server.Set(GroupPath, Enumerable.Range(0, AdminTvAllowances.Limit).Select(i => Entry("source", "s" + i)).ToArray());
        await card.AddAsync(Collection("3", "Kids"));
        Assert.Equal(202, card.Items.Count);
        var shown = 0;
        card.Changed += () => shown = card.Items.Count;
        await card.RemoveAsync(Source("s0").Key);
        Assert.Equal(201, shown);
        Assert.Equal(2, h.Server.Puts.Count);
    }

    [Fact]
    public async Task AFullSetTakesNoMore()
    {
        using var h = new Harness();
        h.Server.Set(GroupPath, Enumerable.Range(0, AdminTvAllowances.Limit).Select(i => Entry("source", "s" + i)).ToArray());
        using var card = h.Card(AdminTvAccessSubjectRef.Group("2"));
        await card.LoadAsync();

        await card.AddAsync(All);

        Assert.True(card.Full);
        Assert.Empty(h.Server.Puts);
    }

    [Fact]
    public async Task AFailedFirstReadCanBeReadAgain()
    {
        using var h = new Harness();
        h.Server.ReadFailures = 1;
        using var card = h.Card(AdminTvAccessSubjectRef.Group("2"));

        await card.LoadAsync();

        Assert.False(card.Loaded);
        Assert.Equal("Could not load permissions.", card.LoadError);

        await card.LoadAsync(force: true);

        Assert.True(card.Loaded);
        Assert.Null(card.LoadError);
    }

    [Fact]
    public async Task ASetReadWithinThirtySecondsIsNotReadAgain()
    {
        using var h = new Harness();
        using var card = h.Card(AdminTvAccessSubjectRef.Group("2"));
        await card.LoadAsync();
        await card.LoadAsync();
        Assert.Single(h.Server.Reads);

        h.Clock.Advance(TimeSpan.FromSeconds(31));
        await card.LoadAsync();
        Assert.Equal(2, h.Server.Reads.Count);
    }

    [Fact]
    public async Task ARefusedTargetIsNamedByItsPlaceAndTheDraftCanBeDiscarded()
    {
        using var h = new Harness();
        using var card = h.Card(AdminTvAccessSubjectRef.Group("2"));
        await card.LoadAsync();
        h.Server.PutProblem = (422, """{"type":"https://silo.example/docs/api/v2/problems/validation_failed","title":"Validation failed","status":422,"errors":[{"location":"body.allowances[0]","code":"not_found","detail":"This source no longer exists"}]}""");

        await card.AddAsync(Source("10"));

        Assert.Equal("All channels in Antenna: This source no longer exists", card.SaveError);
        Assert.True(card.Dirty);
        Assert.True(card.Unsaved);

        card.Discard();

        Assert.False(card.Dirty);
        Assert.Null(card.SaveError);
        Assert.Empty(card.Items);
    }

    [Fact]
    public async Task FailedForcedRefreshOfARefusedDraftPreservesTheConfirmedBaseline()
    {
        using var h = new Harness();
        h.Server.Set(UserPath, Entry("source", "10"));
        using var card = h.Card(AdminTvAccessSubjectRef.User("7"));
        await card.LoadAsync();
        h.Server.PutProblem = (422, "{}");
        await card.AddAsync(All);
        var refusal = card.SaveError;
        Assert.NotNull(refusal);

        h.Server.ReadFailureStatus = HttpStatusCode.ServiceUnavailable;
        h.Server.ReadFailures = 1;
        await card.LoadAsync(force: true);

        Assert.NotNull(card.ReloadError);
        Assert.Equal(refusal, card.SaveError);
        Assert.False(card.OutcomeUnknown);
        Assert.False(card.NeedsReadback);
        Assert.True(card.Dirty);
        card.Discard();
        Assert.False(card.Unsaved);
        Assert.True(card.CanWrite);
        Assert.Equal(Source("10").Key, Assert.Single(card.Items).Key);
        Assert.Single(h.Server.Puts);
    }

    [Fact]
    public async Task FailedVoluntaryRefreshStillAllowsAConditionalRetry()
    {
        using var h = new Harness();
        using var card = h.Card(AdminTvAccessSubjectRef.User("7"));
        await card.LoadAsync();
        h.Server.PutProblem = (422, "{}");
        await card.AddAsync(All);
        h.Server.ReadFailureStatus = HttpStatusCode.ServiceUnavailable;
        h.Server.ReadFailures = 1;
        await card.LoadAsync(force: true);

        Assert.NotNull(card.ReloadError);
        Assert.True(card.CanSave);
        Assert.True(await card.SaveAsync());
        Assert.Equal(2, h.Server.Puts.Count);
        Assert.Equal(h.Server.Puts[0], h.Server.Puts[1]);
        Assert.False(card.Dirty);
    }

    private sealed class StalledBody : HttpContent
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new NotSupportedException();
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            Started.SetResult();
            return Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    [Fact]
    public async Task DeadlineDuringInitialUnauthorizedBodyInvalidatesAnOverlappingRefusedDraft()
    {
        using var h = new Harness();
        using var card = h.Card(AdminTvAccessSubjectRef.User("7"));
        await card.LoadAsync();
        h.Kit.Client.SetTokenRefresher(_ => Task.FromResult(true));
        h.Kit.Client.AdminResourceTimeout = TimeSpan.FromSeconds(1);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Kit.Http.Respond = (_, ct) => { started.SetResult(); return response.Task.WaitAsync(ct); };
        var refresh = card.LoadAsync(force: true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        h.Kit.Http.Respond = h.Server.RespondAsync;
        h.Kit.Client.AdminResourceTimeout = TimeSpan.FromSeconds(30);
        h.Server.PutProblem = (422, "{}");
        await card.AddAsync(All);
        Assert.True(card.CanSave);

        var body = new StalledBody();
        response.SetResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = body });
        await body.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await refresh.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(card.Dirty);
        Assert.False(card.CanWrite);
        Assert.False(await card.SaveAsync());
        Assert.Single(h.Server.Puts);

        await card.RetryReloadAsync();
        Assert.True(await card.SaveAsync());
        Assert.Equal(2, h.Server.Puts.Count);
    }

    private sealed class StalledReplayStream : MemoryStream
    {
        public bool ReadStarted { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadStarted = true;
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    [Fact]
    public async Task DeadlineDuringSuccessfulReplayBodyRemainsATimeout()
    {
        using var h = new Harness();
        using var lease = h.Authority.Capture();
        var body = new StalledReplayStream();
        var attempts = 0;
        h.Kit.Client.SetTokenRefresher(_ => Task.FromResult(true));
        h.Kit.Client.AdminResourceTimeout = TimeSpan.FromSeconds(1);
        h.Kit.Http.Respond = (_, _) => Task.FromResult(++attempts == 1
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) });

        var read = new AdminTvAccessApi(h.Kit.Client).AccessAsync(lease, AdminTvAccessSubjectRef.User("7"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, attempts);
        Assert.True(body.ReadStarted);
    }

    [Fact]
    public async Task CallerCancellationDuringUnauthorizedBodyRemainsCancellation()
    {
        using var h = new Harness();
        using var lease = h.Authority.Capture();
        using var caller = new CancellationTokenSource();
        var body = new StalledBody();
        h.Kit.Client.SetTokenRefresher(_ => Task.FromResult(true));
        h.Kit.Http.Respond = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = body });
        var read = new AdminTvAccessApi(h.Kit.Client).AccessAsync(lease, AdminTvAccessSubjectRef.User("7"), caller.Token);
        await body.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReceiptCannotAuthorizeAnotherEditAfterAnOverlappingDenial(bool receiptFirst)
    {
        using var h = new Harness();
        using var card = h.Card(AdminTvAccessSubjectRef.User("7"));
        await card.LoadAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deny = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Kit.Http.Respond = async (request, ct) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                started.SetResult();
                await deny.Task.WaitAsync(ct);
                return AdminMonitorKit.Json("{}", HttpStatusCode.Forbidden);
            }
            var receipt = await h.Server.RespondAsync(request, ct);
            committed.SetResult();
            await release.Task.WaitAsync(ct);
            return receipt;
        };
        var refresh = card.LoadAsync(force: true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var save = card.AddAsync(All);
        await committed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        h.Kit.Http.Respond = h.Server.RespondAsync;
        if (receiptFirst) { release.SetResult(); await save; }
        deny.SetResult();
        await refresh;
        if (!receiptFirst) { release.SetResult(); await save; }

        Assert.False(card.Unsaved);
        Assert.True(card.ReachesAll);
        Assert.NotNull(card.LoadError);
        Assert.False(card.CanWrite);
        await card.RemoveAsync(All.Key);
        Assert.Single(h.Server.Puts);
        h.Server.WeakVersion = true;
        await card.LoadAsync(force: true);
        Assert.False(card.CanWrite);
        h.Server.WeakVersion = false;
        await card.LoadAsync(force: true);
        Assert.True(card.CanWrite);
        await card.RemoveAsync(All.Key);
        Assert.Equal("\"v2\"", h.Server.Puts[1].IfMatch);
    }

    [Theory]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(422, false)]
    [InlineData(422, true)]
    public async Task DelayedForbiddenRefreshInvalidatesOnlyTheRetainedBaseline(int putStatus, bool rereadBeforeDenial)
    {
        using var h = new Harness();
        using var card = h.Card(AdminTvAccessSubjectRef.User("7"));
        await card.LoadAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Kit.Http.Respond = (_, ct) =>
        {
            started.SetResult();
            return response.Task.WaitAsync(ct);
        };
        var refresh = card.LoadAsync(force: true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        h.Kit.Http.Respond = h.Server.RespondAsync;

        h.Server.PutProblem = (putStatus, "{}");
        await card.AddAsync(All);
        Assert.Single(h.Server.Puts);
        Assert.True(card.Dirty);
        Assert.Equal(putStatus == 422, card.CanWrite);
        Assert.Equal(putStatus == 422, card.CanSave);
        if (rereadBeforeDenial) await card.RetryReloadAsync(); // Same ETag, newly authorized baseline.

        response.SetResult(AdminMonitorKit.Json("{}", HttpStatusCode.Forbidden));
        await refresh;
        Assert.Equal(rereadBeforeDenial, card.CanWrite);
        Assert.Equal(rereadBeforeDenial, card.CanSave);
        if (!rereadBeforeDenial)
        {
            await card.AddAsync(Source("11"));
            Assert.False(await card.SaveAsync());
            Assert.Single(h.Server.Puts);
            await card.RetryReloadAsync();
        }
        Assert.True(await card.SaveAsync());
        Assert.Equal(2, h.Server.Puts.Count);
        Assert.Equal(h.Server.Puts[0], h.Server.Puts[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForbiddenRefreshBlocksWritesUntilAnAuthorizedStrongRead(bool oversized)
    {
        using var h = new Harness();
        using var card = h.Card(AdminTvAccessSubjectRef.User("7"));
        await card.LoadAsync();
        h.Server.PutProblem = (422, "{}");
        await card.AddAsync(All);
        h.Server.ReadFailureStatus = HttpStatusCode.Forbidden;
        if (oversized) h.Server.ReadFailureBody = new string('x', 2 * 1024 * 1024 + 1);
        h.Server.ReadFailures = 1;
        await card.LoadAsync(force: true);

        Assert.NotNull(card.ReloadError);
        Assert.True(card.Dirty);
        Assert.False(card.CanWrite);
        Assert.False(card.CanSave);
        await card.AddAsync(Source("11"));
        Assert.False(await card.SaveAsync());
        Assert.Single(h.Server.Puts);

        await card.RetryReloadAsync();
        Assert.True(await card.SaveAsync());
        Assert.Equal(2, h.Server.Puts.Count);
        Assert.Equal(h.Server.Puts[0], h.Server.Puts[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscardShowsTheLatestReadOnlyGrantsWithoutRebasingTheDraft(bool missing)
    {
        using var h = new Harness();
        h.Server.Set(UserPath, Entry("source", "10"));
        using var card = h.Card(AdminTvAccessSubjectRef.User("7"));
        await card.LoadAsync();
        h.Server.PutProblem = (422, "{}");
        await card.AddAsync(All);
        h.Server.Set(UserPath, Entry("source", "11"));
        h.Server.WeakVersion = !missing;
        h.Server.MissingVersion = missing;
        await card.LoadAsync(force: true);

        Assert.Equal([Source("10").Key, All.Key], card.Items.Select(item => item.Key));
        Assert.Equal(1, card.Changes);
        Assert.False(card.CanSave);
        card.Discard();
        Assert.Equal(Source("11").Key, Assert.Single(card.Items).Key);
        Assert.False(card.CanWrite);
        Assert.NotNull(card.LoadError);
        Assert.Single(h.Server.Puts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnusableRefreshValidatorBlocksARefusedDraftUntilAStrongRead(bool missing)
    {
        using var h = new Harness();
        h.Server.Set(UserPath, Entry("source", "10"));
        using var card = h.Card(AdminTvAccessSubjectRef.User("7"));
        await card.LoadAsync();
        h.Server.PutProblem = (422, "{}");
        await card.AddAsync(All);
        h.Server.WeakVersion = !missing;
        h.Server.MissingVersion = missing;
        await card.LoadAsync(force: true);

        Assert.NotNull(card.ReloadError);
        Assert.False(card.NeedsReadback);
        Assert.False(card.CanWrite);
        Assert.False(card.CanSave);
        await card.AddAsync(Source("11"));
        await card.RemoveAsync(All.Key);
        Assert.False(await card.SaveAsync());
        Assert.True(card.ReachesAll);
        Assert.Equal(2, card.Items.Count);
        Assert.Single(h.Server.Puts);

        h.Server.ReadFailures = 1;
        await card.RetryReloadAsync();
        Assert.False(card.CanWrite);
        Assert.False(card.CanSave);
        if (missing)
        {
            card.Discard();
            Assert.False(card.Dirty);
            Assert.Equal(Source("10").Key, Assert.Single(card.Items).Key);
            Assert.False(card.CanWrite);
            Assert.NotNull(card.LoadError);
        }

        h.Server.WeakVersion = h.Server.MissingVersion = false;
        h.Server.Set(UserPath, Entry("source", "10"));
        await card.LoadAsync(force: true);
        Assert.True(card.CanWrite);
        if (missing) await card.AddAsync(All);
        else Assert.True(await card.SaveAsync());
        Assert.Equal("\"v2\"", h.Server.Puts[1].IfMatch);
    }

    [Fact]
    public async Task SaveAndContinueSucceedsWhenReadbackConfirmsTheLostResponse()
    {
        using var h = new Harness();
        using var card = h.Card(AdminTvAccessSubjectRef.User("7"));
        await card.LoadAsync();
        h.Server.PutProblem = (422, "{}");
        await card.AddAsync(All);
        Assert.True(card.Dirty);
        h.Server.LoseResponse = true;

        Assert.True(await card.SaveAsync());
        Assert.False(card.Dirty);
        Assert.False(card.Saving);
        Assert.False(card.OutcomeUnknown);
        Assert.True(card.ReachesAll);
        Assert.Equal(2, h.Server.Puts.Count);
        Assert.Equal(2, h.Server.Reads.Count);
    }

    [Fact]
    public async Task AnUnconfirmedSaveKeepsTheDraftToSaveAgain()
    {
        using var h = new Harness();
        using var card = h.Card(AdminTvAccessSubjectRef.Group("2"));
        await card.LoadAsync();
        h.Server.PutProblem = (500, "{}");

        await card.AddAsync(All);

        Assert.Equal("Could not save permissions.", card.SaveError);
        Assert.True(card.Dirty);
        Assert.Single(h.Server.Puts);
        Assert.True(card.OutcomeUnknown);
        Assert.True(card.NeedsReadback);
        Assert.Equal(2, h.Server.Reads.Count);
        card.Discard();
        await card.RemoveAsync(All.Key);
        Assert.True(card.Dirty);
        Assert.False(await card.SaveAsync());
        Assert.Single(h.Server.Puts);
        // The first GET overtook the PUT. Its eventual commit must not look discarded.
        h.Server.Set(GroupPath, Entry("all"));
        await card.RetryReloadAsync();
        Assert.False(card.OutcomeUnknown);
        Assert.False(card.Dirty);
        Assert.True(card.ReachesAll);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LostOrMalformedReceiptAfterCommitRequiresVerifiedReadback(bool readFails, bool malformed)
    {
        using var h = new Harness();
        using var card = h.Card(AdminTvAccessSubjectRef.Group("2"));
        await card.LoadAsync();
        h.Server.LoseResponse = !malformed;
        h.Server.MalformedResponse = malformed;
        h.Server.ReadFailures = readFails ? 1 : 0;
        await card.AddAsync(All);
        if (readFails)
        {
            Assert.True(card.OutcomeUnknown);
            Assert.False(card.CanWrite);
            card.Discard();
            await card.RemoveAsync(All.Key);
            Assert.True(card.Dirty);
            Assert.False(await card.SaveAsync());
            await card.RetryReloadAsync();
        }
        Assert.Single(h.Server.Puts);
        Assert.False(card.Dirty);
        Assert.False(card.OutcomeUnknown);
        Assert.True(card.ReachesAll);
        await card.RemoveAsync(All.Key);
        Assert.Equal("\"v2\"", h.Server.Puts[1].IfMatch);
    }

    [Fact]
    public async Task AcknowledgedDepartureAfterFailedReadbackDoesNotRestoreAnOldSnapshot()
    {
        using var h = new Harness();
        using var card = h.Card(AdminTvAccessSubjectRef.Group("2"));
        await card.LoadAsync();
        h.Server.LoseResponse = true;
        h.Server.ReadFailures = 1;
        await card.AddAsync(All);
        Assert.True(card.LeaveUnverified());
        Assert.False(card.Loaded);
        Assert.False(card.CanWrite);
        Assert.False(card.Dirty);
        await card.LoadAsync();
        Assert.True(card.ReachesAll);
    }

    [Theory]
    [InlineData(412)]
    [InlineData(428)]
    public async Task ARejectedValidatorCannotBeReusedEvenAfterRetry(int status)
    {
        using var h = new Harness();
        using var card = h.Card(AdminTvAccessSubjectRef.Group("2"));
        await card.LoadAsync();
        h.Server.PutProblem = (status, "{}");
        await card.AddAsync(All);

        Assert.NotNull(card.ReloadError);
        Assert.True(card.NeedsReadback);
        Assert.False(card.OutcomeUnknown);
        Assert.False(card.CanWrite);
        await card.RetryReloadAsync();
        Assert.NotNull(card.ReloadError);
        await card.AddAsync(Source("10"));
        Assert.False(await card.SaveAsync());
        Assert.Single(h.Server.Puts);
        Assert.Equal(All.Key, Assert.Single(card.Items).Key);

        h.Server.Set(GroupPath, Entry("source", "11"));
        await card.RetryReloadAsync();
        Assert.Null(card.ReloadError);
        Assert.False(card.NeedsReadback);
        Assert.True(await card.SaveAsync());
        Assert.Equal("\"v2\"", h.Server.Puts[1].IfMatch);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(428)]
    public async Task ReadbackWithRemainingChangesRequiresExplicitSave(int status)
    {
        using var h = new Harness();
        using var card = h.Card(AdminTvAccessSubjectRef.Group("2"));
        await card.LoadAsync();
        h.Server.Set(GroupPath, Entry("source", "10"));
        h.Server.PutProblem = (status, "{}");
        await card.AddAsync(All);
        Assert.True(card.ReviewRequired);
        Assert.Equal(2, card.Items.Count);
        await card.AddAsync(Collection("3", "Kids"));
        Assert.Single(h.Server.Puts);
        Assert.True(await card.SaveAsync());
        Assert.Equal("\"v2\"", h.Server.Puts[1].IfMatch);
    }

    [Fact]
    public async Task RetiringInsideTheSavingNotificationCannotReauthorizeADraft()
    {
        using var h = new Harness();
        using var card = h.Card(AdminTvAccessSubjectRef.Group("2"));
        await card.LoadAsync();
        card.Changed += () => { if (card.Saving) h.Authority.Retire(); };
        await card.AddAsync(All);
        Assert.True(h.Authority.IsAvailable);
        Assert.False(card.Dirty);
        Assert.False(card.Loaded);
        Assert.Empty(h.Server.Puts);
    }

    [Fact]
    public async Task AWorkspaceWriterOrExpiredGenerationCannotAdmitALiveWrite()
    {
        using var h = new Harness();
        using var workspace = new SiloPlayer.Core.Services.Admin.Users.AdminUsersWorkspace(h.Authority);
        var generation = workspace.Activate();
        using var card = h.Card(AdminTvAccessSubjectRef.User("7"));
        card.WriteAllowed = () => workspace.IsCurrent(generation) && !workspace.NeedsReloadReview;
        card.TryEnterWrite = () => workspace.TryEnterLiveWrite(generation);
        await card.LoadAsync();
        using (var writer = workspace.TryEnterLiveWrite(generation))
        {
            Assert.NotNull(writer);
            await card.AddAsync(All);
            Assert.Empty(h.Server.Puts);
        }
        Assert.True(await card.SaveAsync());
        workspace.Activate();
        await card.RemoveAsync(All.Key);
        Assert.Single(h.Server.Puts);
        Assert.True(card.ReachesAll);
    }

    [Fact]
    public async Task AWeakVersionIsReadOnlyUntilReloaded()
    {
        using var h = new Harness();
        using var card = h.Card(AdminTvAccessSubjectRef.Group("2"));
        h.Server.WeakVersion = true;
        await card.LoadAsync();
        Assert.True(card.Loaded);
        Assert.False(card.CanWrite);
        Assert.NotNull(card.LoadError);
        await card.AddAsync(All);
        Assert.Empty(h.Server.Puts);
        h.Server.WeakVersion = false;
        await card.LoadAsync(force: true);
        Assert.True(card.CanWrite);
    }

    [Fact]
    public async Task AFailedGroupRefreshReplacesOldGrantsWithRetry()
    {
        using var h = new Harness();
        using var card = h.Card(AdminTvAccessSubjectRef.User("7"));
        h.Server.Set(GroupPath, Entry("all"));
        await card.LoadAsync();
        await card.SetGroupAsync("2");
        Assert.Single(card.GroupItems!);
        h.Clock.Advance(TimeSpan.FromSeconds(31));
        await card.AddAsync(All);
        h.Server.ReadFailures = 1;
        await card.LoadAsync();
        Assert.Null(card.GroupItems);
        Assert.NotNull(card.GroupError);
        h.Server.Set(GroupPath);
        await card.LoadAsync();
        Assert.Empty(card.GroupItems!);
        Assert.Null(card.GroupError);
    }

    [Fact]
    public async Task AnAccountShowsWhatItsGroupGivesAndChangesOnlyItsOwn()
    {
        using var h = new Harness();
        h.Server.Set(GroupPath, Entry("source", "10", name: "Antenna"));
        using var card = h.Card(AdminTvAccessSubjectRef.User("7"));
        await card.SetGroupAsync("2");
        await card.LoadAsync();

        Assert.Equal(["All channels in Antenna"], card.GroupItems!.Select(item => item.Describe()));
        Assert.Empty(card.Items);

        await card.AddAsync(All);

        Assert.Equal(UserPath, h.Server.Puts.Single().Path);
        Assert.Single(card.GroupItems!);

        await card.SetGroupAsync(null);
        Assert.Null(card.GroupItems);
    }

    [Fact]
    public async Task ModeAndChildComeFromTheRead()
    {
        using var h = new Harness();
        h.Server.Mode = "everyone";
        h.Server.Child = true;
        using var card = h.Card(AdminTvAccessSubjectRef.Profile("7", "p 1"));

        await card.LoadAsync();

        Assert.True(card.Everyone);
        Assert.True(card.Child);
        Assert.Equal("/api/v2/admin/tv/access/users/7/profiles/p%201", h.Server.Reads.Single());
    }

    [Fact]
    public async Task AnotherAuthorityDropsTheDraft()
    {
        using var h = new Harness();
        using var card = h.Card(AdminTvAccessSubjectRef.Group("2"));
        await card.LoadAsync();
        h.Server.PutProblem = (500, "{}");
        await card.AddAsync(All);
        Assert.True(card.Dirty);

        h.Kit.Auth.SelectProfile("p2", null, new SiloPlayer.Core.Models.Auth.Profile { Id = "p2", Name = "Other" });

        Assert.False(card.Dirty);
        Assert.False(card.Loaded);
    }

    [Fact]
    public async Task TheAccessPartsAreDrawnOnlyWhereTheServerHasTheRoutes()
    {
        foreach (var (status, supported) in new[] { (200, true), (403, true), (404, false), (405, false), (501, false) })
        {
            using var h = new Harness();
            h.Server.SettingsStatus = status;
            var gate = new AdminTvAccessGate(new AdminTvAvailability(h.Kit.Client, h.Authority), h.Authority);
            Assert.False(gate.Supported);

            await gate.ProbeAsync();

            Assert.Equal(supported, gate.Supported);
        }
    }

    private static JsonObject Entry(string kind, string? id = null, string? name = null, string grantedAt = "2026-12-01T00:00:00Z")
    {
        var target = new JsonObject { ["kind"] = kind };
        if (kind == "source") target["source_id"] = id;
        if (kind == "collection") target["collection_id"] = id;
        var entry = new JsonObject { ["target"] = target, ["channels"] = 3, ["granted_at"] = grantedAt };
        if (name != null) entry[kind == "collection" ? "collection_name" : "source_name"] = name;
        return entry;
    }

    private sealed class Harness : IDisposable
    {
        public AdminMonitorKit Kit { get; } = AdminMonitorKit.Create();
        public Server Server { get; } = new();
        public Clock Clock { get; } = new();
        public AdminMonitorAuthority Authority { get; }

        public Harness()
        {
            Authority = new AdminMonitorAuthority(Kit.Client, Kit.Auth);
            Kit.Http.Respond = Server.RespondAsync;
        }

        public AdminTvAllowances Card(AdminTvAccessSubjectRef subject) => new(new AdminTvAccessApi(Kit.Client), Authority, subject, Clock);

        public void Dispose()
        {
            Authority.Dispose();
            Kit.Dispose();
        }
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerHour;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    private sealed class Server
    {
        private readonly Dictionary<string, (JsonArray Entries, int Version)> _sets = new(StringComparer.Ordinal);
        public List<(string Path, string Body, string IfMatch)> Puts { get; } = [];
        public List<string> Reads { get; } = [];
        public string Mode { get; set; } = "restricted";
        public bool Child { get; set; }
        public int ReadFailures { get; set; }
        public HttpStatusCode ReadFailureStatus { get; set; } = HttpStatusCode.Forbidden;
        public string ReadFailureBody { get; set; } = "{}";
        public bool LoseResponse, MalformedResponse, WeakVersion, MissingVersion;
        public (int Status, string Body)? PutProblem { get; set; }
        public int SettingsStatus { get; set; } = 200;

        /// <summary>Another administrator saves this set.</summary>
        public void Set(string path, params JsonObject[] entries)
        {
            var version = _sets.TryGetValue(path, out var held) ? held.Version + 1 : 1;
            _sets[path] = (new JsonArray(entries.Select(entry => (JsonNode?)entry.DeepClone()).ToArray()), version);
        }

        public async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v2/admin/tv/settings")
                return AdminMonitorKit.Json("""{"enabled":true,"live_enabled":true}""", (HttpStatusCode)SettingsStatus);
            if (!_sets.ContainsKey(path)) _sets[path] = ([], 1);
            if (request.Method == HttpMethod.Get)
            {
                Reads.Add(path);
                if (ReadFailures > 0)
                {
                    ReadFailures--;
                    return AdminMonitorKit.Json(ReadFailureBody, ReadFailureStatus);
                }
                return Answer(path);
            }
            var body = await request.Content!.ReadAsStringAsync(ct);
            var ifMatch = request.Headers.TryGetValues("If-Match", out var values) ? values.Single() : "";
            Puts.Add((path, body, ifMatch));
            if (PutProblem is { } problem)
            {
                PutProblem = null;
                return AdminMonitorKit.Json(problem.Body, (HttpStatusCode)problem.Status);
            }
            var set = _sets[path];
            if (ifMatch != $"\"v{set.Version}\"") return AdminMonitorKit.Json("{}", HttpStatusCode.PreconditionFailed);
            var entries = JsonNode.Parse(body)!["allowances"]!.AsArray().Select(target =>
            {
                var kind = target!["kind"]!.GetValue<string>();
                var id = (target["source_id"] ?? target["collection_id"])?.GetValue<string>();
                return Entry(kind, id, kind == "source" && id == "10" ? "Antenna" : kind == "collection" ? "Kids" : null);
            }).ToArray();
            Set(path, entries);
            if (LoseResponse) { LoseResponse = false; throw new HttpRequestException(); }
            if (MalformedResponse) { MalformedResponse = false; return AdminMonitorKit.Json("""{"allowances":[null]}"""); }
            return Answer(path);
        }

        private HttpResponseMessage Answer(string path)
        {
            var (entries, version) = _sets[path];
            var profile = path.Contains("/profiles/", StringComparison.Ordinal);
            var body = new JsonObject
            {
                ["subject"] = new JsonObject
                {
                    ["kind"] = profile ? "profile" : path.Contains("/users/", StringComparison.Ordinal) ? "user" : "group",
                    ["name"] = "Made-up", ["child"] = profile && Child,
                },
                ["mode"] = Mode,
                ["allowances"] = entries.DeepClone(),
            };
            var response = AdminMonitorKit.Json(body.ToJsonString());
            if (!MissingVersion) response.Headers.TryAddWithoutValidation("ETag", (WeakVersion ? "W/" : "") + $"\"v{version}\"");
            return response;
        }
    }
}
