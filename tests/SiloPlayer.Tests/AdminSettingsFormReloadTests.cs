using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed class AdminSettingsFormReloadTests
{
    private static Dictionary<string, string> Values() => new() { ["host"] = "original", ["redis.db"] = "2" };

    private static AdminSettingsForm Loaded()
    {
        var form = new AdminSettingsForm(["host", "name", "redis.db", "redis.url"], ["redis.url"], Values(), "\"1\"");
        form.ApplyConfigured(["redis.url"]);
        form.Set("name", "draft");
        return form;
    }

    [Theory]
    [InlineData("endpoint")]
    [InlineData("missing-to-empty")]
    [InlineData("secret-status")]
    [InlineData("environment")]
    [InlineData("redis-db")]
    [InlineData("credential")]
    public void ReloadRetiresWholeDraftWhenItsPageCannotBeVerified(string reason)
    {
        var form = Loaded();
        var incoming = Values();
        if (reason == "endpoint") incoming["host"] = "different";
        if (reason == "missing-to-empty") incoming["name"] = "";
        if (reason == "redis-db") form.Set("redis.db", "3");
        if (reason == "credential") form.StageRedisUrl("redis://example.invalid");
        var status = new AdminSettingsSensitiveStatus(reason == "secret-status" ? [] : ["redis.url"],
            reason == "environment" ? ["host"] : []);
        Assert.False(form.ReloadPage(incoming, "\"2\"", true, status, afterConflict: true));
        Assert.Empty(form.DirtyKeys);
        Assert.Equal("", form.Get("redis.url"));
        Assert.Equal("", form.Get("name"));
        Assert.Equal(incoming["host"], form.Get("host"));
        Assert.Equal("2", form.Get("redis.db"));
    }

    [Fact]
    public void FailedReadPreservesGuardAndUnrelatedChangeKeepsDraft()
    {
        var form = Loaded();
        Assert.Throws<InvalidDataException>(() => form.ReloadPage(Values(), "\"2\"", true, null, afterConflict: true));
        Assert.Equal("\"1\"", form.ETag);
        Assert.Equal("draft", form.Get("name"));
        var incoming = Values();
        incoming["other.page"] = "changed";
        Assert.True(form.ReloadPage(incoming, "\"3\"", true, new(["redis.url"], []), afterConflict: true));
        Assert.Equal("draft", form.Get("name"));
        Assert.Equal("\"3\"", form.ETag);
        Assert.Equal(new[] { "name" }, form.DirtyKeys);
    }
}
