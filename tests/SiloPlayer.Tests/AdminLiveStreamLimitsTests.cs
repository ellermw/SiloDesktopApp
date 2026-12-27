using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Admin.Users;

namespace SiloPlayer.Tests;

/// <summary>
/// Live stream limits (official #7062: LiveStreamCountInput.tsx, PlaybackCard.tsx, AccessGroupFields.tsx, accessGroupPolicyChanges.ts). An older server
/// returns none of the three members and refuses them, so nothing may be sent for them there.
/// </summary>
public sealed class AdminLiveStreamLimitsTests
{
    private static JsonObject Obj(string json) => JsonNode.Parse(json)!.AsObject();
    private static JsonElement Element(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Theory]
    [InlineData("", 1, "", null)]                       // emptied to type another number: the last number stays
    [InlineData("7", 1, "7", 7L)]
    [InlineData("007", 1, "7", 7L)]
    [InlineData("0", 1, "0", null)]                     // below the minimum: shown, not taken
    [InlineData("0", 0, "0", 0L)]
    [InlineData("101", 0, "100", 100L)]                 // above the maximum becomes the maximum
    [InlineData("99999999999999999999999", 0, "100", 100L)]
    public void ATypedNumberIsClampedAndAnEmptiedBoxKeepsTheLastOne(string raw, long min, string shown, long? taken)
    {
        Assert.True(AdminLiveStreamLimits.Typed(raw, min, AdminLiveStreamLimits.MaxPriority, out var text, out var value));
        Assert.Equal(shown, text);
        Assert.Equal(taken, value);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("2a")]
    [InlineData(" 2")]
    public void AnythingButDigitsIsNotTaken(string raw) => Assert.False(AdminLiveStreamLimits.Typed(raw, 0, 100, out _, out _));

    [Fact]
    public void VideoTranscodingNeverComesToMoreThanTheTotal()
    {
        AdminUserVideoTranscoding Limit(long max) => new(AdminUserVideoTranscoding.Limit, max);
        var unlimited = new AdminUserVideoTranscoding(AdminUserVideoTranscoding.Unlimited);
        var off = new AdminUserVideoTranscoding(AdminUserVideoTranscoding.Off);
        Assert.Equal(Limit(2), AdminLiveStreamLimits.WithinTotal(Limit(5), 2));
        Assert.Equal(Limit(1), AdminLiveStreamLimits.WithinTotal(Limit(1), 2));
        Assert.Equal(Limit(2), AdminLiveStreamLimits.WithinTotal(unlimited, 2));
        Assert.Equal(unlimited, AdminLiveStreamLimits.WithinTotal(unlimited, 0));
        Assert.Equal(off, AdminLiveStreamLimits.WithinTotal(off, 2));
        Assert.True(AdminLiveStreamLimits.AboveTotal(3, 2));
        Assert.True(AdminLiveStreamLimits.AboveTotal(long.MaxValue, 2));
        Assert.False(AdminLiveStreamLimits.AboveTotal(2, 2));
        Assert.False(AdminLiveStreamLimits.AboveTotal(3, 0));
        Assert.False(AdminLiveStreamLimits.AboveTotal(null, 2));
        Assert.False(AdminLiveStreamLimits.AnyLive(0, 0));
        Assert.True(AdminLiveStreamLimits.AnyLive(1, 0));
        Assert.True(AdminLiveStreamLimits.AnyLive(0, -1));
        Assert.True(AdminLiveStreamLimits.AnyLive(0, null));
        Assert.Equal("Total streams is 2, so no more than that can play.", AdminLiveStreamLimitsText.AboveTotal(2));
    }

    [Fact]
    public void TheStandardCountInheritsLikeOtherRowsAndIsUnknownOnAnOlderServer()
    {
        var group = Obj("""{"id":"g1","max_streams":5,"conditional_live_streams":3}""");
        var user = Obj("""{"id":"2","role":"user","access_group_id":"g1","conditional_live_streams":null,"effective_policy":{"conditional_live_streams":-1}}""");
        Assert.Equal(-1, AdminUserAccountEdit.InheritHints(user, "g1", [group], null).ConditionalLiveStreams);
        user["conditional_live_streams"] = 0;
        Assert.Equal(3, AdminUserAccountEdit.InheritHints(user, "g1", [group], null).ConditionalLiveStreams);
        var older = Obj("""{"id":"2","role":"user","access_group_id":"g1","effective_policy":{"max_streams":1}}""");
        Assert.Null(AdminUserAccountEdit.InheritHints(older, "g1", [Obj("""{"id":"g1","max_streams":5}""")], null).ConditionalLiveStreams);
    }

    [Fact]
    public void ANewAccountSendsTheStandardCountOnlyWhenItIsOverridden()
    {
        var bare = new JsonObject();
        new UserPolicyState().WriteCreateFields(bare);
        Assert.False(bare.ContainsKey("conditional_live_streams"));
        var body = new JsonObject();
        new UserPolicyState { ConditionalLiveStreams = 0 }.WriteCreateFields(body);
        Assert.Equal(0, body["conditional_live_streams"]!.GetValue<long>());
    }

    [Fact]
    public void TheAccountBodiesAcceptTheThreeMembersWithinTheServersBounds()
    {
        foreach (var name in new[] { "AdminAccountCreateBody", "AdminAccountUpdateBody" })
        {
            var properties = AdminUsersContract.Schema(name)["properties"]!.AsObject();
            void Accepts(string key, JsonNode? value) => AdminUsersContract.ValidateValue(key, properties[key]!.AsObject(), value);
            Accepts("conditional_live_streams", -1); Accepts("conditional_live_streams", 0); Accepts("conditional_live_streams", null);
            Accepts("reserved_live_streams", 0); Accepts("live_stream_priority", 100);
            Assert.Throws<ArgumentException>(() => Accepts("conditional_live_streams", -2));
            Assert.Throws<ArgumentException>(() => Accepts("reserved_live_streams", -1));
            Assert.Throws<ArgumentException>(() => Accepts("reserved_live_streams", null));
            Assert.Throws<ArgumentException>(() => Accepts("live_stream_priority", 101));
        }
    }

    [Fact]
    public async Task APlaybackSaveSendsTheLiveLimitsItChangedUnderTheAccountsTag()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        kit.Http.Respond = (request, _) =>
        {
            if (request.Method != HttpMethod.Get) return Task.FromResult(AdminMonitorKit.Json("{}"));
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/capabilities")) return Task.FromResult(AdminMonitorKit.Json("""{"available":true,"allowed":true,"state":"available","guarded_configuration":true}"""));
            var id = path.Split('/').Last();
            var reply = AdminMonitorKit.Json(new JsonObject { ["id"] = id, ["username"] = "Synthetic", ["role"] = id == "1" ? "admin" : "user", ["is_owner"] = id == "1", ["enabled"] = true }.ToJsonString());
            reply.Headers.ETag = new EntityTagHeaderValue("\"account-v1\"");
            return Task.FromResult(reply);
        };
        var api = new AdminUsersApi(kit.Client);
        var review = await api.ReviewAsync(lease, "2");
        await api.WriteAsync(lease, review, new(AdminUsersOperation.UpdatePolicy, new JsonObject { ["conditional_live_streams"] = null, ["reserved_live_streams"] = 2, ["live_stream_priority"] = 80 }));
        var body = Element(kit.Http.Bodies.Last());
        Assert.Equal(["conditional_live_streams", "reserved_live_streams", "live_stream_priority"], body.EnumerateObject().Select(member => member.Name));
        Assert.Equal(JsonValueKind.Null, body.GetProperty("conditional_live_streams").ValueKind);
        Assert.Equal(2, body.GetProperty("reserved_live_streams").GetInt32());
        Assert.Equal(80, body.GetProperty("live_stream_priority").GetInt32());
    }

    private const string Group = """
        {"id":"2","name":"Family","description":"","library_ids":null,"max_playback_quality":"","download_allowed":true,"download_transcode_allowed":false,"transcode_allowed":true,
         "audio_transcode_allowed":true,"max_streams":2,"max_transcodes":0,"max_remote_stream_bitrate_kbps":0,"max_local_stream_bitrate_kbps":0,"max_profiles":5,"allowed_permissions":null,
         "requests_allowed":true,"is_default":false
        """;

    [Fact]
    public void ReloadKeepsOnlyLocalEditsSupportedByTheFreshGroup()
    {
        const string key = AdminAccessGroupBody.LiveStreams;
        JsonObject Stored(string suffix) => AdminAccessGroupBody.Stored(Element(Group + suffix + "}"));
        var original = Stored(",\"conditional_live_streams\":-1");
        var restricted = Stored(",\"conditional_live_streams\":0");
        var older = Stored("");
        var draft = (JsonObject)original.DeepClone();
        draft["name"] = "Renamed";
        var merged = AdminAccessGroupBody.Rebase(original, draft, restricted, out var conflicts);
        Assert.Empty(conflicts);
        Assert.Equal("Renamed", merged["name"]!.GetValue<string>());
        Assert.Equal(0, AdminAccessGroupBody.ForSave(merged)[key]!.GetValue<int>());

        draft[key] = 2;
        merged = AdminAccessGroupBody.Rebase(original, draft, restricted, out conflicts);
        Assert.Equal(key, Assert.Single(conflicts));
        Assert.Equal(2, merged[key]!.GetValue<int>());
        merged = AdminAccessGroupBody.Rebase(original, draft, older, out _);
        Assert.False(AdminAccessGroupBody.ForSave(merged).ContainsKey(key));
        merged = AdminAccessGroupBody.Rebase(older, merged, restricted, out conflicts);
        Assert.Empty(conflicts);
        Assert.Equal(0, merged[key]!.GetValue<int>());
    }

    [Theory]
    [InlineData("conditional_live_streams", "null", true)]
    [InlineData("conditional_live_streams", "-1", true)]
    [InlineData("conditional_live_streams", "-2", false)]
    [InlineData("conditional_live_streams", "\"2\"", false)]
    [InlineData("reserved_live_streams", "null", false)]
    [InlineData("reserved_live_streams", "1.5", false)]
    [InlineData("reserved_live_streams", "2147483648", false)]
    [InlineData("live_stream_priority", "100", true)]
    [InlineData("live_stream_priority", "101", false)]
    public void AccountRowsRequireSupportedValues(string key, string json, bool valid)
    {
        Assert.False(AdminLiveStreamLimits.ValidAccountField(new JsonObject(), key));
        Assert.Equal(valid, AdminLiveStreamLimits.ValidAccountField(new JsonObject { [key] = JsonNode.Parse(json) }, key));
    }

    [Fact]
    public async Task AGroupSaveCarriesTheStandardCountOnlyForAServerThatReturnedIt()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        var api = new AdminUserResourcesApi(kit.Client);
        foreach (var (stored, sent) in new[] { (Group + ",\"conditional_live_streams\":-1}", (int?)-1), (Group + ",\"conditional_live_streams\":0}", 0), (Group + "}", (int?)null) })
        {
            kit.Http.Respond = (_, _) =>
            {
                var reply = AdminMonitorKit.Json(stored);
                reply.Headers.ETag = new EntityTagHeaderValue("\"r1\"");
                return Task.FromResult(reply);
            };
            var editor = await api.GetGroupAsync(lease, "2");
            var draft = AdminAccessGroupBody.Stored(editor.Value);
            await api.SaveGroupAsync(lease, editor, JsonSerializer.SerializeToElement(AdminAccessGroupBody.ForSave(draft)));
            var body = Element(kit.Http.Bodies.Last());
            if (sent == null) Assert.False(body.TryGetProperty("conditional_live_streams", out _));
            else Assert.Equal(sent.Value, body.GetProperty("conditional_live_streams").GetInt32());
        }
    }

    [Fact]
    public async Task AGroupStandardCountBelowUnlimitedIsNotSent()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        var api = new AdminUserResourcesApi(kit.Client);
        kit.Http.Respond = (_, _) =>
        {
            var reply = AdminMonitorKit.Json(Group + ",\"conditional_live_streams\":1}");
            reply.Headers.ETag = new EntityTagHeaderValue("\"r1\"");
            return Task.FromResult(reply);
        };
        var editor = await api.GetGroupAsync(lease, "2");
        var draft = AdminAccessGroupBody.Stored(editor.Value);
        draft["conditional_live_streams"] = -2;
        await Assert.ThrowsAsync<ArgumentException>(() => api.SaveGroupAsync(lease, editor, JsonSerializer.SerializeToElement(AdminAccessGroupBody.ForSave(draft))));
        Assert.Single(kit.Http.Requests);
    }

    [Fact]
    public void AChangedStandardCountIsAnEditAndAMoveNamesIt()
    {
        var stored = AdminAccessGroupBody.Stored(Element(Group + ",\"conditional_live_streams\":-1}"));
        var draft = (JsonObject)stored.DeepClone();
        Assert.True(AdminAccessGroupBody.Same(draft, stored));
        draft["conditional_live_streams"] = 0;
        Assert.False(AdminAccessGroupBody.Same(draft, stored));

        var changes = AdminAccessGroupBody.PolicyChanges(AdminAccessGroupBody.NoGroupPolicy, Element(Group + ",\"conditional_live_streams\":0}"), new Dictionary<string, string>())
            .ToDictionary(change => change.Label);
        Assert.Equal(("Unlimited", "2"), (changes["Total streams"].From, changes["Total streams"].To));
        Assert.Equal(("Unlimited", "Not allowed"), (changes["Standard live streams"].From, changes["Standard live streams"].To));
        var older = AdminAccessGroupBody.PolicyChanges(AdminAccessGroupBody.NoGroupPolicy, Element(Group + "}"), new Dictionary<string, string>());
        Assert.DoesNotContain(older, change => change.Label == "Standard live streams");
    }

    [Theory]
    [InlineData("reserved_live_streams", "reserved live streams")]
    [InlineData("conditional_live_streams", "standard live streams")]
    [InlineData("live_stream_priority", "live stream priority")]
    public void ABackupRestoreDifferenceNamesTheLimit(string field, string words)
    {
        var difference = new AdminBackupRestorePolicyDifference { Field = field, Here = "2", Backup = "0" };
        Assert.Equal($"This server's default access allows more {words} than the backup did (2 here, 0 in the backup).",
            AdminBackupRestoreModel.PolicyDifferenceSentence(null, difference));
        Assert.Equal($"This server's Family group allows more {words} than the backup did (2 here, 0 in the backup).",
            AdminBackupRestoreModel.PolicyDifferenceSentence("Family", difference));
    }
}
