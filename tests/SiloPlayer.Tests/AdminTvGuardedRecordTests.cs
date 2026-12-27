using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>A record edited under its validator, and a form carried over to a newer one (WebUI <c>useGuardedEditor.ts</c>, <c>adminTvLogic.test.ts</c>).</summary>
public sealed class AdminTvGuardedRecordTests
{
    private sealed record Form(string Name, string Number, string Genre, string Order);

    private static readonly AdminTvFormField<Form>[] Fields =
    [
        new("name", form => form.Name, (form, from) => form with { Name = from.Name }),
        new("number", form => form.Number, (form, from) => form with { Number = from.Number }),
        new("genre", form => form.Genre, (form, from) => form with { Genre = from.Genre }),
        new("order", form => form.Order, (form, from) => form with { Order = from.Order }),
    ];

    private static ApiException Refused(int status, params (string Location, string Detail)[] fields) =>
        new("refused", "Not this way.", status) { ProblemType = "validation_failed", FieldErrors = [.. fields.Select(field => new ApiFieldError(field.Location, "invalid", field.Detail))] };

    [Fact]
    public void AFormIsRebasedFieldByField()
    {
        var rebased = AdminTvRebase.Of(new Form("Mine", "1", "Drama", "aired"), new("A", "1", "Drama", "shuffle"), new("A2", "1", "Comedy", "added"), Fields);
        Assert.Equal(new Form("Mine", "1", "Comedy", "aired"), rebased.Next);
        Assert.Equal(["genre"], rebased.Updated);
        Assert.Equal(["name", "order"], rebased.Kept);
        Assert.Equal(["name", "order"], rebased.Overwrites);
        // An edit that is what the other administrator stored too is no edit any more.
        Assert.Empty(AdminTvRebase.Of(new Form("A2", "1", "", ""), new("A", "1", "", ""), new("A2", "1", "", ""), Fields).Kept);
    }

    [Fact]
    public async Task AConflictStopsEveryWriteUntilTheRecordIsReadAgain()
    {
        var record = new AdminTvGuardedRecord<string>("one", () => true, () => { });
        Assert.False(await record.SaveAsync(_ => throw Refused(412)));
        Assert.Equal((true, "", false), (record.HasConflict, record.Error, record.SaveFailed));
        Assert.False(await record.SaveAsync(_ => throw new InvalidOperationException("nothing is written")));
        // A read that fails leaves the conflict, and says so.
        Assert.Null(await record.ReloadAsync(_ => throw Refused(500)));
        Assert.Equal((true, "Not this way.", false), (record.HasConflict, record.Error, record.SaveFailed));
        Assert.Equal<(string, string)?>(("one", "two"), await record.ReloadAsync(_ => Task.FromResult("two")));
        Assert.Equal((false, "", "two"), (record.HasConflict, record.Error, record.Record));
        Assert.True(await record.SaveAsync(held => Task.FromResult<string?>(held + "!")));
        Assert.Equal("two!", record.Record);
    }

    [Fact]
    public async Task ARefusalIsHeldByMemberAndGoesWithTheLastOfThem()
    {
        var record = new AdminTvGuardedRecord<string>("one", () => true, () => { });
        await record.SaveAsync(_ => throw Refused(422, ("body.name", "Too long."), ("body.name", "Second."), ("body.schedule_rule.sources", "None."), ("query.x", "No.")));
        Assert.Equal((true, "Not this way."), (record.SaveFailed, record.Error));
        Assert.Equal([("name", "Too long."), ("schedule_rule.sources", "None.")], record.FieldErrors.Select(pair => (pair.Key, pair.Value)));
        record.ClearFieldErrors(member => member == "number");
        Assert.Equal(2, record.FieldErrors.Count);
        record.ClearFieldErrors(member => member == "name");
        Assert.Equal("Not this way.", record.Error);
        record.ClearFieldErrors(member => member.StartsWith("schedule_rule"));
        Assert.Equal("", record.Error);
        // A failure that named no field has no field to clear.
        await record.SaveAsync(_ => throw Refused(500));
        record.ClearFieldErrors(_ => true);
        Assert.Equal("Not this way.", record.Error);
    }

    [Fact]
    public async Task OneWriteRunsAtATimeAndNothingIsSaidOnceTheAuthorityEnded()
    {
        var current = true;
        var raised = 0;
        var record = new AdminTvGuardedRecord<string>("one", () => current, () => raised++);
        var held = new TaskCompletionSource<string?>();
        var first = record.SaveAsync(_ => held.Task);
        Assert.Equal((true, 1), (record.IsBusy, raised));
        Assert.False(await record.SaveAsync(_ => Task.FromResult<string?>("second")));
        Assert.Null(await record.ReloadAsync(_ => Task.FromResult("third")));
        current = false;
        held.SetException(new OperationCanceledException());
        Assert.False(await first);
        Assert.Equal((false, "", "one"), (record.IsBusy, record.Error, record.Record));
    }
}
