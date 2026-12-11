using System.Reflection;
using SiloPlayer.Core.Models;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class SettingsPersistenceSafetyTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "silo-settings-" + Guid.NewGuid().ToString("N"));
    private string SettingsPath => Path.Combine(_directory, "settings.json");

    [Fact]
    public void TruncatedSettingsFileFallsBackToDefaultsAndIsPreserved()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(SettingsPath, "{\"siloCastEnabled\":false,\"servers\":[{\"url\":\"https://exa");

        var settings = new SettingsService(_directory).Load();

        Assert.True(settings.SiloCastEnabled);
        Assert.False(File.Exists(SettingsPath));
        Assert.StartsWith("{\"siloCastEnabled\":false", File.ReadAllText(SettingsPath + ".corrupt"));
    }

    [Fact]
    public void NullCollectionsInAValidFileAreRestoredAndTheRestIsKept()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(SettingsPath, """
            {"siloCastEnabled":false,"uiTextScale":"large","servers":null,"hiddenLibraryIds":null,
             "audiobookPlaybackRates":null,"tasteSeedDismissedProfileIds":null,
             "tasteSeedBannerDismissedProfileIds":null,"adminNavOpenTopics":null}
            """);

        var service = new SettingsService(_directory);
        var settings = service.Load();

        // Startup reads Servers.Count before any window exists; a null list stopped every launch.
        Assert.Empty(settings.Servers);
        Assert.Empty(settings.HiddenLibraryIds);
        Assert.Empty(settings.AudiobookPlaybackRates);
        Assert.Empty(settings.TasteSeedDismissedProfileIds);
        Assert.Empty(settings.TasteSeedBannerDismissedProfileIds);
        Assert.Empty(settings.AdminNavOpenTopics);
        Assert.False(settings.SiloCastEnabled);
        Assert.Equal("large", settings.UiTextScale);
        // The file is valid JSON: it is read, not set aside as corrupt.
        Assert.True(File.Exists(SettingsPath));
        Assert.False(File.Exists(SettingsPath + ".corrupt"));

        service.AddServer("https://silo.example.test", "Home");
        Assert.Single(new SettingsService(_directory).Load().Servers);
    }

    [Fact]
    public void NullEntriesInsideCollectionsAreDroppedAndRealOnesKept()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(SettingsPath, """
            {"servers":[null,{"url":null,"name":null},{"url":"https://silo.example.test","name":"Home"}],
             "audiobookPlaybackRates":{"gone":null,"book":{"rate":1.5}},
             "tasteSeedDismissedProfileIds":[null,"profile-1"]}
            """);

        var service = new SettingsService(_directory);
        var settings = service.Load();

        Assert.Equal(2, settings.Servers.Count);
        Assert.Equal("", settings.Servers[0].Url);
        Assert.Equal("", settings.Servers[0].Name);
        Assert.Equal("https://silo.example.test", settings.Servers[1].Url);
        Assert.Equal(1.5, Assert.Single(settings.AudiobookPlaybackRates).Value.Rate);
        Assert.Equal(["profile-1"], settings.TasteSeedDismissedProfileIds);
        // The server helpers compare every saved address; a null one used to throw there.
        service.UpdateLastUsed("https://silo.example.test");
        service.RemoveServer("https://silo.example.test");
        Assert.Single(service.Load().Servers);
    }

    [Fact]
    public void FailedReplacementPreservesThePreviousFileAndNextSaveCanRecover()
    {
        var service = new SettingsService(_directory);
        var settings = service.Load();
        service.Save(settings);
        var previous = File.ReadAllBytes(SettingsPath);
        using (var held = new FileStream(SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            settings.UiTextScale = "large";
            var failure = Record.Exception(() => service.Save(settings));
            Assert.True(failure is IOException or UnauthorizedAccessException,
                "The destination is locked against replacement; the save must fail without truncating it.");
            Assert.Equal(previous, File.ReadAllBytes(SettingsPath));
        }
        service.Save(settings);
        Assert.Equal("large", new SettingsService(_directory).Load().UiTextScale);
        Assert.False(File.Exists(SettingsPath + ".tmp"));
    }

    [Fact]
    public void SaveReplacesTheFileWithoutLeavingATemporaryCopy()
    {
        var service = new SettingsService(_directory);
        var settings = service.Load();
        settings.SiloCastEnabled = false;
        service.Save(settings);
        settings.UiTextScale = "large";
        service.Save(settings);

        var reloaded = new SettingsService(_directory).Load();
        Assert.False(reloaded.SiloCastEnabled);
        Assert.Equal("large", reloaded.UiTextScale);
        Assert.False(File.Exists(SettingsPath + ".tmp"));
    }

    [Fact]
    public void StaleTemporaryFileFromAnInterruptedSaveDoesNotReplaceSettings()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(SettingsPath, "{\"siloCastEnabled\":false}");
        File.WriteAllText(SettingsPath + ".tmp", "{\"siloCast");

        Assert.False(new SettingsService(_directory).Load().SiloCastEnabled);
    }

    [Fact]
    public async Task ABackgroundSaveReachesTheFileAndLeavesNoTemporaryCopy()
    {
        var service = new SettingsService(_directory);
        var settings = service.Load();
        settings.PlayerVolume = 37;

        await service.SaveInBackground(settings);

        Assert.Equal(37, new SettingsService(_directory).Load().PlayerVolume);
        Assert.False(File.Exists(SettingsPath + ".tmp"));
    }

    [Fact]
    public async Task AnOlderBackgroundSaveNeverReplacesALaterSave()
    {
        // The volume save snapshots on the UI thread and writes later. Whichever write reaches the
        // disk step second, the later snapshot must be what the file holds.
        for (var attempt = 0; attempt < 25; attempt++)
        {
            var service = new SettingsService(_directory);
            var settings = service.Load();
            settings.PlayerVolume = 10;
            var background = service.SaveInBackground(settings);
            settings.PlayerVolume = 20;
            service.Save(settings);
            await background;

            Assert.Equal(20, new SettingsService(_directory).Load().PlayerVolume);
        }
    }

    [Fact]
    public async Task OlderSynchronousSaveDoesNotUndoNewerBackgroundTextWeight()
    {
        var service = new SettingsService(_directory);
        var stronger = new AppSettings { UiTextWeight = "strong" };
        var normal = new AppSettings();
        var notifications = 0;
        service.TextWeightChanged += () => Interlocked.Increment(ref notifications);

        // Let the older save take its snapshot, but keep it from completing until after
        // the newer background save takes its snapshot and records the normal weight.
        var fileLock = typeof(SettingsService).GetField("_fileLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(service)!;
        Task older;
        Task newer;
        bool snapshotTaken;
        lock (fileLock)
        {
            older = Task.Factory.StartNew(() => service.Save(stronger), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            snapshotTaken = SpinWait.SpinUntil(() => ReferenceEquals(service.Load(), stronger), TimeSpan.FromSeconds(5));
            newer = service.SaveInBackground(normal);
        }

        await Task.WhenAll(older, newer);

        Assert.True(snapshotTaken, "The older save must take its snapshot first.");
        Assert.Equal(normal.UiTextWeight, new SettingsService(_directory).Load().UiTextWeight);
        Assert.Equal(0, notifications);
        service.Save(stronger);
        Assert.Equal(1, notifications);
    }

    [Fact]
    public async Task BackgroundSavesTakenInOrderEndOnTheLastOne()
    {
        var service = new SettingsService(_directory);
        var settings = service.Load();
        var writes = new List<Task>();
        for (var volume = 1; volume <= 40; volume++)
        {
            settings.PlayerVolume = volume;
            writes.Add(service.SaveInBackground(settings));
        }
        await Task.WhenAll(writes);

        Assert.Equal(40, new SettingsService(_directory).Load().PlayerVolume);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
