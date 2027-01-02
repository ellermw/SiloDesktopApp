using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed class AdminMonitorLoggingControllerTests
{
    [Fact]
    public async Task SettingsTimeoutSettlesLoadingAndAllowsReload()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        kit.Http.Respond = (_, _) => Task.FromException<HttpResponseMessage>(new TaskCanceledException("timeout", new TimeoutException()));
        using var controller = new LoggingController(new(kit.Client), authority);
        await controller.OpenAsync();
        Assert.False(controller.State.Loading);
        Assert.False(controller.State.Loaded);
        Assert.NotNull(controller.State.Error);
        Assert.True(controller.State.Owner!.IsCurrent);

        kit.Http.Respond = (request, _) => Task.FromResult(AdminMonitorDiagnosticsControllerTests.Reply(request.RequestUri!.AbsolutePath));
        using var action = controller.CaptureAction();
        await controller.ReloadAsync(action);
        Assert.True(controller.State.Loaded);
        Assert.Null(controller.State.Error);
    }

    [Fact]
    public async Task SaveAndReloadTimeoutsKeepDraftAndSettleBusyState()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        kit.Http.Respond = (request, _) => Task.FromResult(AdminMonitorDiagnosticsControllerTests.Reply(request.RequestUri!.AbsolutePath));
        using var controller = new LoggingController(new(kit.Client), authority);
        await controller.OpenAsync();
        controller.Set("server.log_level", "debug");
        using var action = controller.CaptureAction();
        kit.Http.Respond = (_, _) => Task.FromException<HttpResponseMessage>(new TaskCanceledException("timeout", new TimeoutException()));
        await controller.SaveAsync(action);
        Assert.False(controller.State.Saving);
        Assert.NotNull(controller.State.Error);
        Assert.Single(controller.State.DirtyKeys);
        Assert.Equal("debug", controller.State.Values["server.log_level"]);
        await controller.ReloadAsync(action);
        Assert.False(controller.State.Reloading);
        Assert.NotNull(controller.State.Error);
        await controller.SaveAsync(action);
        Assert.Equal(2, kit.Http.Requests.Count(request => request.StartsWith("PUT")));
    }

    [Fact]
    public async Task TransportCatchUpKeepsTheDraftAndAllowsSavingUnderTheNewContext()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        kit.Http.Respond = (request, _) => Task.FromResult(AdminMonitorDiagnosticsControllerTests.Reply(request.RequestUri!.AbsolutePath));
        using var controller = new LoggingController(new(kit.Client), authority);
        await controller.OpenAsync();
        controller.Set("server.log_level", "debug");
        var owner = controller.State.Owner!;
        using var action = controller.CaptureAction();
        Assert.True(kit.Client.TryInvalidateAccessContext(owner.Context, out var updated, transportCatchUp: true));
        Assert.Same(owner, controller.State.Owner);
        Assert.Single(controller.State.DirtyKeys);
        Assert.Equal("debug", controller.State.Values["server.log_level"]);
        Assert.Equal(updated, action.Context);
        kit.Http.Respond = (_, _) =>
        {
            var response = AdminMonitorKit.Json("""{"values":{"server.log_level":"debug"},"restart_required":false}""");
            response.Headers.ETag = new("\"two\"");
            return Task.FromResult(response);
        };
        await controller.SaveAsync(action);
        Assert.False(controller.State.Saving);
        Assert.Empty(controller.State.DirtyKeys);
        Assert.NotNull(controller.State.Notice);
        Assert.Single(kit.Http.Requests.Where(request => request.StartsWith("PUT")));
    }

    [Fact]
    public async Task RestartRegistryFailureDoesNotBlockSettingsOrDiscardDraft()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        kit.Http.Respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/restart-keys") ? AdminMonitorKit.Json("{}", HttpStatusCode.NotFound) : AdminMonitorDiagnosticsControllerTests.Reply(request.RequestUri.AbsolutePath));
        using var controller = new LoggingController(new(kit.Client), authority);
        await controller.OpenAsync();
        Assert.True(controller.State.Loaded);
        controller.Set("server.log_quiet", "metadata");
        Assert.Single(controller.State.DirtyKeys);
        Assert.True(controller.State.ServerAdvancedOpen);
        Assert.Empty(controller.State.RestartKeys.Keys);
        controller.Discard();
        Assert.Empty(controller.State.DirtyKeys);
    }

    [Theory]
    [InlineData("server.log_level")]
    [InlineData("opslog.max_rows")]
    [InlineData("diagnostics.uploads_enabled")]
    public async Task ConflictReloadKeepsEditsOnlyWhenAllLoggingValuesAreUnchanged(string serverChangedKey)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var reloading = false;
        var failReload = false;
        var original = new Dictionary<string, string>
        {
            ["server.log_level"] = "info",
            ["opslog.retention_days"] = "7",
            ["opslog.max_rows"] = "100",
            ["diagnostics.uploads_enabled"] = "false",
        };
        var changed = new Dictionary<string, string>(original)
        {
            [serverChangedKey] = serverChangedKey switch
            {
                "server.log_level" => "warn",
                "opslog.max_rows" => "200",
                _ => "true",
            },
        };
        kit.Http.Respond = (request, _) =>
        {
            if (request.Method == HttpMethod.Put)
                return Task.FromResult(AdminMonitorKit.Json("{}", HttpStatusCode.PreconditionFailed));
            if (request.RequestUri!.AbsolutePath.EndsWith("/sensitive-status"))
                return Task.FromResult(AdminMonitorKit.Json("""{"configured":[],"managed_by_env":[]}"""));
            if (!request.RequestUri.AbsolutePath.EndsWith("/effective"))
                return Task.FromResult(AdminMonitorDiagnosticsControllerTests.Reply(request.RequestUri.AbsolutePath));
            if (failReload)
                return Task.FromResult(AdminMonitorKit.Json("{}", HttpStatusCode.ServiceUnavailable));
            var response = AdminMonitorKit.Json(System.Text.Json.JsonSerializer.Serialize(reloading ? changed : original));
            response.Headers.ETag = new(reloading ? "\"two\"" : "\"one\"");
            return Task.FromResult(response);
        };
        using var controller = new LoggingController(new(kit.Client), authority);
        await controller.OpenAsync();
        controller.Set("server.log_level", "debug");
        controller.Set("opslog.retention_days", "14");
        using var action = controller.CaptureAction();
        await controller.SaveAsync(action);
        Assert.True(controller.State.Conflict);
        Assert.Equal(AdminSettingsForm.ConflictMessage, controller.State.Error);
        await controller.SaveAsync(action);
        Assert.Single(kit.Http.Requests.Where(request => request.StartsWith("PUT")));

        failReload = true;
        await controller.ReloadAsync(action);
        Assert.True(controller.State.Conflict);
        Assert.Equal(AdminSettingsForm.ConflictMessage, controller.State.Error);
        Assert.NotNull(controller.State.ReloadError);
        Assert.Equal(2, controller.State.DirtyKeys.Count);
        Assert.Equal("debug", controller.State.Values["server.log_level"]);

        failReload = false;
        reloading = true;
        await controller.ReloadAsync(action);
        Assert.False(controller.State.Conflict);
        Assert.Null(controller.State.Error);
        Assert.Null(controller.State.ReloadError);
        if (serverChangedKey == "diagnostics.uploads_enabled")
        {
            Assert.Equal(2, controller.State.DirtyKeys.Count);
            Assert.Equal("debug", controller.State.Values["server.log_level"]);
            Assert.Equal("14", controller.State.Values["opslog.retention_days"]);
        }
        else
        {
            Assert.Empty(controller.State.DirtyKeys);
            Assert.Equal(changed["server.log_level"], controller.State.Values["server.log_level"]);
            Assert.Equal("7", controller.State.Values["opslog.retention_days"]);
        }
    }

    [Fact]
    public async Task ProfileVerificationRequiredDiscardsUnsavedDraftImmediately()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        kit.Http.Respond = (request, _) => Task.FromResult(AdminMonitorDiagnosticsControllerTests.Reply(request.RequestUri!.AbsolutePath));
        using var controller = new LoggingController(new(kit.Client), authority);
        await controller.OpenAsync();
        controller.Set("server.log_level", "debug");
        Assert.Single(controller.State.DirtyKeys);
        var owner = controller.State.Owner!;
        using var action = controller.CaptureAction();
        var context = owner.Context;

        kit.Auth.HandleProfileVerificationRequired(new(context.AuthenticationGeneration, context.RequestContextGeneration, context.ProfileId));

        Assert.True(owner.Token.IsCancellationRequested);
        Assert.False(controller.IsActionCurrent(action));
        Assert.Null(controller.State.Owner);
        Assert.Empty(controller.State.DirtyKeys);
        Assert.Empty(controller.State.Values);
        Assert.False(controller.State.Loaded);
        Assert.True(authority.IsAvailable);
        await controller.OpenAsync();
        Assert.True(controller.State.Owner!.IsCurrent);
        Assert.Empty(controller.State.DirtyKeys);
    }

    [Fact]
    public async Task LateSaveCannotRestoreRetiredDraftOrShowSuccess()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var ack = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.Http.Respond = (request, _) => request.Method == HttpMethod.Put ? ack.Task : Task.FromResult(AdminMonitorDiagnosticsControllerTests.Reply(request.RequestUri!.AbsolutePath));
        using var controller = new LoggingController(new(kit.Client), authority);
        await controller.OpenAsync();
        controller.Set("server.log_level", "debug");
        using var action = controller.CaptureAction();
        var save = controller.SaveAsync(action);
        authority.Retire();
        var response = AdminMonitorKit.Json("""{"values":{"server.log_level":"debug"},"restart_required":true}""");
        response.Headers.ETag = new("\"two\"");
        ack.SetResult(response);
        await save;
        Assert.Empty(controller.State.Values);
        Assert.Null(controller.State.Notice);
        Assert.False(controller.State.RestartRequired);
    }
}
