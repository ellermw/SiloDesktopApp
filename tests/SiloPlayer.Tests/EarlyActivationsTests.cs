using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>
/// A second launch forwards its argument (a link or a sign-in callback) to the running copy. The
/// running copy listens from the moment it owns the instance, before its window exists.
/// </summary>
public sealed class EarlyActivationsTests
{
    [Fact]
    public void ArgumentsThatArriveBeforeTheWindowAreHandedOverInOrder()
    {
        var early = new EarlyActivations();

        Assert.True(early.TryHold("silo://first"));
        Assert.True(early.TryHold("silo://second"));

        Assert.Equal(["silo://first", "silo://second"], early.Release());
    }

    [Fact]
    public void AfterTheHandOverNothingIsHeld()
    {
        var early = new EarlyActivations();
        Assert.True(early.TryHold("silo://first"));
        early.Release();

        // The window takes later arguments itself; holding one now would lose it.
        Assert.False(early.TryHold("silo://later"));
        Assert.Empty(early.Release());
    }

    [Fact]
    public void AnArgumentIsNeverBothHeldAndRefusedWhenTheHandOverRaces()
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var early = new EarlyActivations();
            var held = false;
            IReadOnlyList<string> released = [];
            Parallel.Invoke(
                () => held = early.TryHold("silo://racing"),
                () => released = early.Release());

            // Held means the hand-over returned it; refused means the caller delivers it directly.
            Assert.Equal(held, released.Contains("silo://racing"));
        }
    }

    [Fact]
    public void TheAppListensBeforeItBuildsTheWindowAndDeliversWhatArrivedEarly()
    {
        var app = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "App.xaml.cs"));
        var launched = app[app.IndexOf("protected override void OnLaunched", StringComparison.Ordinal)..];

        var listen = launched.IndexOf("StartActivationPipeListener();", StringComparison.Ordinal);
        var window = launched.IndexOf("_window = new MainWindow();", StringComparison.Ordinal);
        var shown = launched.IndexOf("_window.Activate();", StringComparison.Ordinal);
        var release = launched.IndexOf("_earlyActivations.Release()", StringComparison.Ordinal);
        Assert.True(listen >= 0 && listen < window, "The activation listener must start before the window is built.");
        Assert.True(release > shown, "Early arguments are delivered once the window is shown.");
        Assert.Contains("if (_earlyActivations.TryHold(argument)) continue;", app);
        // The listener reads on a worker, so the UI thread being busy with startup does not delay it.
        Assert.Contains("_ = Task.Run(() => ListenForActivationsAsync(token));", app);
    }

    [Fact]
    public void TheWindowCloseFlushesLogsWithATimeLimit()
    {
        var app = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "App.xaml.cs"));
        var closed = app[app.IndexOf("_window.Closed += (_, _) =>", StringComparison.Ordinal)..];
        closed = closed[..closed.IndexOf("};", StringComparison.Ordinal)];

        Assert.Contains("PlayerService.FlushLogs(TimeSpan.FromSeconds(2));", closed);
        Assert.DoesNotContain("PlayerService.FlushLogs();", closed);
    }
}
