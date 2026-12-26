using System.Security.Cryptography;
using System.Text;
using SiloPlayer.Core.Models.Updates;
using SiloPlayer.Core.Services.DirectConnections;
using SiloPlayer.Core.Services.Updates;

namespace SiloPlayer.Tests;

/// <summary>Item 2: finding the helper and the hash it must have, in an unpackaged layout and in an installed version.</summary>
public sealed class DirectConnectionLocatorTests : IDisposable
{
    private static readonly byte[] HelperBytes = Encoding.UTF8.GetBytes("synthetic direct engine helper");
    private static readonly string HelperSha = Convert.ToHexString(SHA256.HashData(HelperBytes)).ToLowerInvariant();
    private readonly string _sandbox = Path.Combine(Path.GetTempPath(), "silo-dc-locator-" + Guid.NewGuid().ToString("N"));

    public DirectConnectionLocatorTests() => Directory.CreateDirectory(_sandbox);

    public void Dispose()
    {
        try { Directory.Delete(_sandbox, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Unpackaged(bool helper = true, string? record = null)
    {
        var app = Path.Combine(_sandbox, "app");
        var engine = Path.Combine(app, DirectEngineLocator.DirectoryName);
        Directory.CreateDirectory(engine);
        if (helper) File.WriteAllBytes(Path.Combine(engine, DirectEngineLocator.HelperFileName), HelperBytes);
        if (record != null) File.WriteAllText(Path.Combine(engine, DirectEngineLocator.RecordFileName), record);
        return app;
    }

    private static DirectEngineLocation LocateUnpackaged(string app)
        => DirectEngineLocator.Locate(Path.Combine(app, "SiloPlayer.exe"), app, _ => null);

    [Fact]
    public void DirectConnectionLocatorReadsTheUnpackagedRecord()
    {
        var app = Unpackaged(record: "{\"file\":\"SiloPlayer.DirectEngine.exe\",\"sha256\":\"" + HelperSha + "\",\"length\":30}");
        var location = LocateUnpackaged(app);
        Assert.True(location.Found);
        Assert.Null(location.Refusal);
        Assert.Equal(Path.Combine(app, "DirectEngine", "SiloPlayer.DirectEngine.exe"), location.Options!.HelperPath);
        Assert.Equal(HelperSha, location.Options.ExpectedSha256);
        Assert.Equal(app, location.Options.InstallDirectory);
    }

    [Fact]
    public void DirectConnectionLocatorWithoutAProcessPathUsesTheBaseDirectory()
    {
        var app = Unpackaged(record: "{\"sha256\":\"" + HelperSha + "\"}");
        var calls = 0;
        var location = DirectEngineLocator.Locate(null, app + Path.DirectorySeparatorChar, _ => { calls++; return null; });
        Assert.True(location.Found);
        Assert.Equal(0, calls);
        Assert.Equal(app, location.Options!.InstallDirectory);
    }

    [Fact]
    public void DirectConnectionLocatorWithoutTheHelperRefuses()
        => Assert.Equal(DirectEngineLocator.HelperMissing,
            LocateUnpackaged(Unpackaged(helper: false, record: "{\"sha256\":\"" + HelperSha + "\"}")).Refusal);

    [Fact]
    public void DirectConnectionLocatorWithoutTheRecordRefuses()
    {
        var location = LocateUnpackaged(Unpackaged());
        Assert.False(location.Found);
        Assert.Equal(DirectEngineLocator.RecordMissing, location.Refusal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"sha256\":5}")]
    [InlineData("{\"sha256\":null}")]
    [InlineData("{\"sha256\":\"abc\"}")]
    [InlineData("{\"sha256\":\"zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz\"}")]
    public void DirectConnectionLocatorRefusesAMalformedRecord(string record)
    {
        var location = LocateUnpackaged(Unpackaged(record: record));
        Assert.False(location.Found);
        Assert.Equal(DirectEngineLocator.RecordInvalid, location.Refusal);
    }

    [Fact]
    public void DirectConnectionLocatorRefusesAnOversizedRecord()
    {
        var location = LocateUnpackaged(Unpackaged(record: "{\"sha256\":\"" + HelperSha + "\",\"pad\":\"" + new string('x', 70_000) + "\"}"));
        Assert.Equal(DirectEngineLocator.RecordInvalid, location.Refusal);
    }

    // ---- Installed ----

    private sealed record Installed(string Root, string Version, string Executable);

    private async Task<Installed> InstallAsync(bool helperInInventory = true, bool helperOnDisk = true)
    {
        var root = Path.Combine(_sandbox, "installation");
        var numeric = ReleaseVersion.Parse("1.2.3").GetWindowsVersion().ToString(4);
        var version = Path.Combine(root, "versions", numeric);
        Directory.CreateDirectory(version);
        await File.WriteAllTextAsync(Path.Combine(version, "SiloPlayer.exe"), "synthetic executable");
        await File.WriteAllTextAsync(Path.Combine(version, "SiloPlayer.dll"), "synthetic assembly");
        await File.WriteAllTextAsync(Path.Combine(root, "SiloPlayer.Launcher.dll"), "immutable synthetic Protocol1 bootstrap");
        var helper = Path.Combine(version, DirectEngineLocator.DirectoryName, DirectEngineLocator.HelperFileName);
        if (helperInInventory)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(helper)!);
            await File.WriteAllBytesAsync(helper, HelperBytes);
        }
        var manifest = await UpdatePackBuilder.BuildAsync(version, null, Path.Combine(_sandbox, "pack"), ReleaseVersion.Parse("1.2.3"));
        SideBySideInstallation.Initialize(root, manifest);
        if (!helperInInventory && helperOnDisk)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(helper)!);
            await File.WriteAllBytesAsync(helper, HelperBytes);
        }
        if (helperInInventory && !helperOnDisk) File.Delete(helper);
        return new(root, version, Path.Combine(version, "SiloPlayer.exe"));
    }

    [Fact]
    public async Task DirectConnectionLocatorReadsTheInstalledInventory()
    {
        var installed = await InstallAsync();
        var elsewhere = Unpackaged(record: "{\"sha256\":\"" + new string('0', 64) + "\"}");
        var location = DirectEngineLocator.Locate(installed.Executable, elsewhere, path =>
        {
            Assert.Equal(installed.Executable, path);
            return installed.Root;
        });
        Assert.True(location.Found, location.Refusal);
        Assert.Equal(Path.Combine(installed.Version, "DirectEngine", "SiloPlayer.DirectEngine.exe"), location.Options!.HelperPath);
        Assert.Equal(HelperSha, location.Options.ExpectedSha256, ignoreCase: true);
        Assert.Equal(installed.Version, location.Options.InstallDirectory);
    }

    [Fact]
    public async Task DirectConnectionLocatorRefusesAnInstalledHelperTheInventoryDoesNotName()
    {
        var installed = await InstallAsync(helperInInventory: false);
        var location = DirectEngineLocator.Locate(installed.Executable, _sandbox, _ => installed.Root);
        Assert.Equal(DirectEngineLocator.EntryMissing, location.Refusal);
    }

    [Fact]
    public async Task DirectConnectionLocatorRefusesAnInstalledVersionWithoutTheHelper()
    {
        var installed = await InstallAsync(helperOnDisk: false);
        var location = DirectEngineLocator.Locate(installed.Executable, _sandbox, _ => installed.Root);
        Assert.Equal(DirectEngineLocator.HelperMissing, location.Refusal);
    }

    [Fact]
    public async Task DirectConnectionLocatorRefusesAnInstalledVersionWithoutItsInventory()
    {
        var installed = await InstallAsync();
        File.Delete(Path.Combine(installed.Version, SideBySideInstallation.InventoryFileName));
        var location = DirectEngineLocator.Locate(installed.Executable, _sandbox, _ => installed.Root);
        Assert.Equal(DirectEngineLocator.RecordMissing, location.Refusal);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"TransactionId\":\"00000000000000000000000000000000\",\"Manifest\":null}")]
    public async Task DirectConnectionLocatorRefusesAMalformedInventory(string inventory)
    {
        var installed = await InstallAsync();
        File.WriteAllText(Path.Combine(installed.Version, SideBySideInstallation.InventoryFileName), inventory);
        var location = DirectEngineLocator.Locate(installed.Executable, _sandbox, _ => installed.Root);
        Assert.False(location.Found);
        Assert.Equal(DirectEngineLocator.RecordInvalid, location.Refusal);
    }

    [Fact]
    public async Task DirectConnectionLocatorRefusesAProcessOutsideTheInstalledVersions()
    {
        var installed = await InstallAsync();
        var stray = Path.Combine(installed.Root, "stray");
        Directory.CreateDirectory(Path.Combine(stray, DirectEngineLocator.DirectoryName));
        File.Copy(Path.Combine(installed.Version, "SiloPlayer.exe"), Path.Combine(stray, "SiloPlayer.exe"));
        File.WriteAllBytes(Path.Combine(stray, DirectEngineLocator.DirectoryName, DirectEngineLocator.HelperFileName), HelperBytes);
        File.Copy(Path.Combine(installed.Version, SideBySideInstallation.InventoryFileName), Path.Combine(stray, SideBySideInstallation.InventoryFileName));
        var location = DirectEngineLocator.Locate(Path.Combine(stray, "SiloPlayer.exe"), _sandbox, _ => installed.Root);
        Assert.Equal(DirectEngineLocator.RecordInvalid, location.Refusal);
    }
}

/// <summary>Item 7: the app events that read the capability again.</summary>
public sealed class DirectConnectionRefetchTriggerTests
{
    [Fact]
    public void DirectConnectionForegroundRefetchesAtMostOnceAMinute()
    {
        var clock = new DirectConnectionTestClock();
        var refetches = 0;
        using var triggers = new DirectConnectionRefetchTriggers(() => refetches++, clock);
        triggers.OnForeground();
        triggers.OnForeground();
        Assert.Equal(1, refetches);
        clock.Advance(TimeSpan.FromSeconds(59));
        triggers.OnForeground();
        Assert.Equal(1, refetches);
        clock.Advance(TimeSpan.FromSeconds(1));
        triggers.OnForeground();
        Assert.Equal(2, refetches);
    }

    [Fact]
    public void DirectConnectionResumeRefetchesAtOnce()
    {
        var clock = new DirectConnectionTestClock();
        var refetches = 0;
        using var triggers = new DirectConnectionRefetchTriggers(() => refetches++, clock);
        triggers.OnForeground();
        triggers.OnResume();
        triggers.OnResume();
        Assert.Equal(3, refetches);
    }

    [Fact]
    public void DirectConnectionNetworkChangesAreDebounced()
    {
        var clock = new DirectConnectionTestClock();
        var refetches = 0;
        using var triggers = new DirectConnectionRefetchTriggers(() => refetches++, clock);
        triggers.OnNetworkChanged();
        clock.Advance(TimeSpan.FromSeconds(2));
        triggers.OnNetworkChanged();
        clock.Advance(TimeSpan.FromSeconds(2));
        triggers.OnNetworkChanged();
        Assert.Equal(0, refetches);
        clock.Advance(DirectConnectionRefetchTriggers.NetworkDebounce);
        Assert.Equal(1, refetches);
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(1, refetches);
        triggers.OnNetworkChanged();
        clock.Advance(DirectConnectionRefetchTriggers.NetworkDebounce);
        Assert.Equal(2, refetches);
    }

    [Fact]
    public void DirectConnectionTriggersDoNothingAfterDispose()
    {
        var clock = new DirectConnectionTestClock();
        var refetches = 0;
        var triggers = new DirectConnectionRefetchTriggers(() => refetches++, clock);
        triggers.OnNetworkChanged();
        triggers.Dispose();
        clock.Advance(TimeSpan.FromMinutes(1));
        triggers.OnForeground();
        triggers.OnResume();
        Assert.Equal(0, refetches);
        Assert.Empty(clock.Pending);
    }

    [Fact]
    public void DirectConnectionTriggerSurvivesAFailingRefetch()
    {
        var triggers = new DirectConnectionRefetchTriggers(() => throw new InvalidOperationException("stopped"), new DirectConnectionTestClock());
        triggers.OnResume();
        triggers.Dispose();
    }

    [Fact]
    public async Task DirectConnectionTriggersPostARefetchToTheService()
    {
        var clock = new DirectConnectionTestClock();
        var api = new FakeDirectConnectionsApi(clock);
        await using var service = new DirectConnectionService(api, new FakeDirectEngineHost(),
            new DirectConnectionNodeKeyStore(new DirectConnectionMemoryCredentials()), null, clock, new DirectConnectionCaptureLog(),
            new FakeDirectConnectionInstanceLock());
        service.SetAccount(new Core.Api.DirectConnectionSession(DirectConnectionSamples.ServerUrl, "account-1", 1));
        await service.SettleAsync();
        var reads = api.CapabilityETags.Count;
        using var triggers = new DirectConnectionRefetchTriggers(service, clock);
        triggers.OnResume();
        await service.SettleAsync();
        Assert.True(api.CapabilityETags.Count > reads);
    }
}
