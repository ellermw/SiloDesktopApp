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
    public void TheLaunchAndBothEarlyArgumentsAreHandledOnceInOrder()
    {
        var early = new EarlyActivations();
        Assert.True(early.TryHold("silo://first"));
        Assert.True(early.TryHold("silo://second"));

        var pending = new PendingActivations();
        pending.Enqueue("silo://launch");
        foreach (var argument in early.Release())
            pending.Enqueue(argument);

        var handled = new List<string>();
        bool Handle(string argument)
        {
            handled.Add(argument);
            return argument == "silo://launch";
        }

        Assert.True(pending.DrainReady(_ => true, Handle));
        Assert.False(pending.DrainReady(_ => true, Handle));
        Assert.Equal(["silo://launch", "silo://first", "silo://second"], handled);
    }

    [Fact]
    public void ArgumentsRemainQueuedBehindOneThatNeedsServerSelection()
    {
        const string serverLink = "https://silo.example.test/reset-password#synthetic";
        const string laterLink = "silo://later";
        var pending = new PendingActivations();
        pending.Enqueue(serverLink);
        pending.Enqueue(laterLink);

        var handled = new List<string>();
        bool Handle(string argument) { handled.Add(argument); return true; }

        Assert.False(pending.DrainReady(argument => argument != serverLink, Handle));
        Assert.Empty(handled);
        Assert.True(pending.HasPending);
        Assert.True(pending.DrainReady(_ => true, Handle));
        Assert.Equal([serverLink, laterLink], handled);
        Assert.False(pending.HasPending);
    }

    [Fact]
    public void TwoRecoveryLinksQueuedDuringCancelledDirtyAdminCloseWaitForTheDepartureDecision()
    {
        const string first = "https://silo.example.test/reset-password#first";
        const string second = "https://silo.example.test/sign-in-link#second";
        var pending = new PendingActivations();
        var attempted = new List<string>();
        var closing = true;
        var adminNavigationPending = false;
        bool Drain() => pending.DrainReady(_ => !closing && !adminNavigationPending, argument =>
        {
            attempted.Add(argument);
            if (argument == first) adminNavigationPending = true;
            return true;
        });

        pending.Enqueue(first);
        pending.Enqueue(second);
        Assert.False(Drain());
        closing = false; // Cancelling close preserves the dirty draft.
        Assert.True(Drain());
        Assert.Equal([first], attempted);
        Assert.True(pending.HasPending);
        Assert.False(Drain());
        adminNavigationPending = false;
        Assert.True(Drain());
        Assert.Equal([first, second], attempted);
        Assert.False(pending.HasPending);

        // The WinUI shell must check the guard per argument and resume even without a Navigated event.
        var root = Path.Combine(TestRepository.Root, "src", "SiloPlayer");
        var window = File.ReadAllText(Path.Combine(root, "MainWindow.xaml.cs"));
        Assert.Contains("argument => !_receiverShutdownStarted && !_adminNavigationPending", window);
        var admin = File.ReadAllText(Path.Combine(root, "MainWindow.AdminMonitor.cs"));
        var release = admin.IndexOf("_adminNavigationPending = false;", StringComparison.Ordinal);
        Assert.True(release >= 0);
        Assert.Contains("TryConsumePendingActivation();", admin[release..admin.IndexOf("private void OnMaintenanceCatalogChanged", release, StringComparison.Ordinal)]);
    }

    [Fact]
    public void CancellingBackToAppResumesRecoveryWithoutAnotherNavigationOrActivation()
    {
        const string link = "https://silo.example.test/sign-in-link#synthetic";
        var pending = new PendingActivations();
        var attempted = new List<string>();
        var adminNavigationPending = true;
        bool Drain() => pending.DrainReady(_ => !adminNavigationPending, argument =>
        {
            attempted.Add(argument);
            return true;
        });

        pending.Enqueue(link);
        Assert.False(Drain());
        Assert.True(pending.HasPending);
        adminNavigationPending = false; // Back to App cancelled; no Navigated event.
        Assert.True(Drain());
        Assert.Equal([link], attempted);
        Assert.False(pending.HasPending);

        // Both WinUI departure paths must schedule that drain even on an early return.
        var root = Path.Combine(TestRepository.Root, "src", "SiloPlayer");
        var window = File.ReadAllText(Path.Combine(root, "MainWindow.xaml.cs"));
        var admin = File.ReadAllText(Path.Combine(root, "MainWindow.AdminMonitor.cs"));
        static string Method(string source, string name)
        {
            var start = source.IndexOf($"void {name}(", StringComparison.Ordinal);
            Assert.True(start >= 0);
            return source[start..source.IndexOf("\n    }", start, StringComparison.Ordinal)];
        }
        foreach (var body in new[] { Method(window, "NavigateToHome"), Method(admin, "OnAdminNavigating") })
        {
            Assert.Contains("_adminNavigationPending = true;", body);
            Assert.Contains("await shell.CanLeaveAsync()", body);
            Assert.Contains("finally { CompleteAdminNavigation(); }", body);
        }
        var complete = Method(admin, "CompleteAdminNavigation");
        var release = complete.IndexOf("_adminNavigationPending = false;", StringComparison.Ordinal);
        var dispatch = complete.IndexOf("DispatcherQueue.TryEnqueue(", StringComparison.Ordinal);
        var retry = complete.IndexOf("TryConsumePendingActivation();", StringComparison.Ordinal);
        Assert.True(release >= 0 && dispatch > release && retry > dispatch);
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
        var initial = launched.IndexOf("MainWindowInstance.ActivateFromArgument(e.Arguments);", StringComparison.Ordinal);
        var shown = launched.IndexOf("_window.Activate();", StringComparison.Ordinal);
        var release = launched.IndexOf("_earlyActivations.Release()", StringComparison.Ordinal);
        Assert.True(listen >= 0 && listen < window, "The activation listener must start before the window is built.");
        Assert.True(initial > window && initial < shown, "The primary launch argument must go to the window first.");
        Assert.True(release > shown, "Early arguments are delivered once the window is shown.");
        var close = launched.IndexOf("_window.Closed +=", release, StringComparison.Ordinal);
        Assert.Contains("MainWindowInstance.ActivateFromArgument(argument);", launched[release..close]);
        Assert.Contains("if (_earlyActivations.TryHold(argument)) continue;", app);
        // The listener reads on a worker, so the UI thread being busy with startup does not delay it.
        Assert.Contains("_ = Task.Run(() => ListenForActivationsAsync(token));", app);
    }

    [Fact]
    public void TheWindowQueuesArgumentsUntilTheNavigationHostLoads()
    {
        var window = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "MainWindow.xaml.cs"));
        var activate = window.IndexOf("public void ActivateFromArgument(", StringComparison.Ordinal);
        var drain = window.IndexOf("private bool TryConsumePendingActivation()", activate, StringComparison.Ordinal);
        var activation = window[activate..drain];
        var enqueue = activation.IndexOf("_pendingActivations.Enqueue(argument);", StringComparison.Ordinal);
        var consume = activation.IndexOf("if (_navigationHostLoaded) TryConsumePendingActivation();", StringComparison.Ordinal);
        Assert.True(enqueue >= 0 && consume > enqueue);
        Assert.Contains("_pendingActivations.DrainReady(", window[drain..]);

        var loaded = window.IndexOf("private async void NavView_Loaded(", StringComparison.Ordinal);
        var hostLoaded = window[loaded..activate];
        var ready = hostLoaded.IndexOf("_navigationHostLoaded = true;", StringComparison.Ordinal);
        var consumeOnLoad = hostLoaded.IndexOf("if (TryConsumePendingActivation()) return;", StringComparison.Ordinal);
        Assert.True(ready >= 0 && consumeOnLoad > ready);
    }

    [Fact]
    public void TheWindowCloseFlushesLogsWithATimeLimit()
    {
        var app = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "App.xaml.cs"));
        var closed = app[app.IndexOf("_window.Closed += (_, _) =>", StringComparison.Ordinal)..];
        closed = closed[..closed.IndexOf("};", StringComparison.Ordinal)];

        Assert.Contains("PlayerService.FlushLogsWithTimeout(TimeSpan.FromSeconds(2));", closed);
        Assert.DoesNotContain("PlayerService.FlushLogs();", closed);
    }
}
