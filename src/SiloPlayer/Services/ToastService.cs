using SiloPlayer.Controls;
using SiloPlayer.Core.Services;
using System.Runtime.CompilerServices;

namespace SiloPlayer.Services;

/// <summary>
/// F2: Application-wide toast notification service. Call
/// <see cref="Success"/> / <see cref="Error"/> / <see cref="Info"/> /
/// <see cref="Warning"/> from any ViewModel or page to surface transient
/// feedback; calls are no-ops until MainWindow wires up a
/// <see cref="ToastContainer"/> via <see cref="Register"/>.
///
/// Replaces the old <c>StatusToast</c> inline border in AdminSettingsDetailPage
/// (B27) and 20+ other ad-hoc status-message sites across the app.
/// </summary>
public class ToastService
{
    private ToastContainer? _container;
    private Microsoft.UI.Dispatching.DispatcherQueue? _dispatcher;
    private PlaybackToastHost? _playbackHost;

    /// <summary>
    /// Called once from <see cref="MainWindow"/> once the container is
    /// loaded. The service keeps a weak-ish reference (nulled on app close)
    /// and dispatches all <c>Show</c> calls to the container's UI thread.
    /// </summary>
    public void Register(ToastContainer container, Microsoft.UI.Dispatching.DispatcherQueue dispatcher)
    {
        _playbackHost?.Dispose();
        _container = container;
        _dispatcher = dispatcher;
        _playbackHost = container.Parent is Panel shell ? new PlaybackToastHost(container, shell, dispatcher) : null;
    }

    internal void SetPlaybackSurface(MpvVideoWindow surface) => _playbackHost?.SetPlaybackSurface(surface);

    public void Unregister()
    {
        _playbackHost?.Dispose();
        _playbackHost = null;
        _container = null;
        _dispatcher = null;
    }

    public void Success(string message) => Show(message, ToastContainer.ToastKind.Success);
    /// <param name="durationMs">How long the toast stays: longer than usual where its action is the quick way back.</param>
    public void Success(string message, string actionLabel, Func<Task> action, int durationMs = 4000)
        => Show(message, ToastContainer.ToastKind.Success, actionLabel, action, durationMs: durationMs);
    public void Error(string message, [CallerMemberName] string member = "",
        [CallerFilePath] string file = "", [CallerLineNumber] int line = 0, Func<bool>? isCurrent = null)
    {
        using var scope = LocalLog.BeginOperation(LocalLog.CurrentOperationId ?? Guid.NewGuid().ToString("N"));
        LocalLog.AppendLine("errors.txt", $"utc={DateTime.UtcNow:O} version={typeof(App).Assembly.GetName().Version} action={LocalLog.CurrentOperationId} toast caller={Path.GetFileName(file)}:{line}:{member} message={LocalLog.RedactDiagnosticText(message)}");
        Show(message, ToastContainer.ToastKind.Error, isCurrent: isCurrent);
    }

    public void Error(Exception exception, string? message = null,
        [CallerMemberName] string member = "", [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        using var scope = LocalLog.BeginOperation(LocalLog.CurrentOperationId ?? Guid.NewGuid().ToString("N"));
        LocalLog.AppendLine("errors.txt", $"action={LocalLog.CurrentOperationId} displayedMessage={LocalLog.RedactDiagnosticText(message ?? exception.Message)}");
        LocalLog.AppendException("errors.txt", exception,
            $"toast version={typeof(App).Assembly.GetName().Version} caller={Path.GetFileName(file)}:{line}:{member}");
        LocalLog.AppendLines("errors.txt", App.GetUiDiagnosticSnapshot().Select(entry => $"action={LocalLog.CurrentOperationId} ui={entry}"));
        Show(message ?? exception.Message, ToastContainer.ToastKind.Error);
    }
    public void Info(string message) => Show(message, ToastContainer.ToastKind.Info);
    /// <summary>A message that stays as long as it takes to read, over the picture too.</summary>
    internal void Timed(string message, bool isError, int milliseconds)
        => Show(message, isError ? ToastContainer.ToastKind.Error : ToastContainer.ToastKind.Info, durationMs: milliseconds);
    public void Warning(string message) => Show(message, ToastContainer.ToastKind.Warning);
    public void Warning(string message, string actionLabel, Func<Task> action, int durationMs = 4000)
        => Show(message, ToastContainer.ToastKind.Warning, actionLabel, action, durationMs: durationMs);

    internal void PlaybackEnded(string message, TaskCompletionSource? key, bool replaceOnly = false)
    {
        var container = _container;
        var dispatcher = _dispatcher;
        if (container == null || dispatcher == null || !dispatcher.TryEnqueue(() =>
        {
            if (!ReferenceEquals(_container, container)) { key?.TrySetResult(); return; }
            try { container.ShowPlaybackEnd(message, key, replaceOnly); }
            catch (Exception ex)
            {
                key?.TrySetResult();
                LocalLog.AppendException("errors.txt", ex, "ToastService.PlaybackEnded");
            }
        })) key?.TrySetResult();
    }

    /// <summary>A persistent toast whose completion replaces its contents in the same position.</summary>
    internal Action<string?, ToastContainer.ToastKind> StartProgress(string message, string detail, Func<bool> isCurrent)
    {
        var container = _container;
        var dispatcher = _dispatcher;
        if (container == null || dispatcher == null) return (_, _) => { };
        Microsoft.UI.Xaml.Controls.Border? toast = null;
        dispatcher.TryEnqueue(() =>
        {
            if (ReferenceEquals(_container, container) && isCurrent())
                toast = container.ShowProgress(message, detail);
        });
        return (completion, kind) => dispatcher.TryEnqueue(() =>
        {
            if (toast == null || !ReferenceEquals(_container, container)) return;
            container.FinishProgress(toast, isCurrent() ? completion : null, kind);
            toast = null;
        });
    }

    private void Show(string message, ToastContainer.ToastKind kind, string? actionLabel = null, Func<Task>? action = null,
        Func<bool>? isCurrent = null, int durationMs = 4000)
    {
        var container = _container;
        var dispatcher = _dispatcher;
        var actionId = LocalLog.CurrentOperationId;
        if (container == null || dispatcher == null) return;
        dispatcher.TryEnqueue(() =>
        {
            // A queued callback must not dereference a service that was
            // unregistered or replaced after it was queued.
            if (!ReferenceEquals(_container, container) || isCurrent?.Invoke() == false) return;
            try { container.Show(message, kind, durationMs, actionLabel, action); }
            catch (Exception ex) { LocalLog.AppendException("errors.txt", ex, "ToastService.Show", actionId); }
        });
    }
}
