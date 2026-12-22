using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace SiloPlayer.Core.Services;

public static partial class LocalLog
{
    public const long DefaultMaxBytes = 2 * 1024 * 1024;
    public const string LogDirectoryEnvironmentVariable = "SILOPLAYER_LOG_DIRECTORY";
    private static readonly object s_gate = new();
    private static readonly Lazy<string> s_defaultDirectory = new(() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SiloPlayer"));
    private const int MaxBestEffortWrites = 1024;
    private static readonly TimeSpan s_writeThroughFallbackTimeout = TimeSpan.FromSeconds(2);
    private sealed record PendingWrite(string? Path, long MaxBytes, int ArchiveCount, string Text, TaskCompletionSource? Completion);
    private static readonly ConcurrentQueue<PendingWrite> s_deferred = new();
    private static int s_bestEffortWrites;
    private static int s_drainingDeferred;
    [ThreadStatic] private static bool t_writeThrough;
    private static readonly AsyncLocal<string?> s_operation = new();
    private static readonly AsyncLocal<string?> s_operationDirectory = new();

    public static string? CurrentOperationId => s_operation.Value;

    public static IDisposable BeginOperation(string operationId, string? logDirectory = null)
    {
        var previous = s_operation.Value;
        var previousDirectory = s_operationDirectory.Value;
        s_operation.Value = operationId;
        s_operationDirectory.Value = logDirectory ?? previousDirectory;
        return new OperationScope(previous, previousDirectory);
    }

    /// <summary>
    /// Until disposed, this thread's appends attempt a direct file write before
    /// returning, even on the UI thread. On a file-sharing failure, worker
    /// threads wait briefly for a queued write; STA threads hand off without
    /// waiting to avoid a COM modal loop. Intended for crash handlers.
    /// </summary>
    public static IDisposable BeginWriteThrough()
    {
        var previous = t_writeThrough;
        t_writeThrough = true;
        return new WriteThroughScope(previous);
    }

    private sealed class WriteThroughScope(bool previous) : IDisposable
    {
        public void Dispose() => t_writeThrough = previous;
    }

    private sealed class OperationScope(string? previous, string? previousDirectory) : IDisposable
    {
        public void Dispose()
        {
            s_operation.Value = previous;
            s_operationDirectory.Value = previousDirectory;
        }
    }

    /// <summary>Records caught failures as well as fatal ones, without exception Data,
    /// request bodies, headers or signed URLs. Logging must never replace the failure.</summary>
    public static void AppendException(string fileName, Exception exception, string operation,
        string? operationId = null, string? logDirectory = null)
    {
        try
        {
            var lines = new List<string>
            {
                $"utc={DateTime.UtcNow:O} action={operationId ?? CurrentOperationId ?? Guid.NewGuid().ToString("N")} operation={RedactDiagnosticText(operation)}"
            };
            void Record(Exception failure, int depth)
            {
                if (depth > 16) { lines.Add("exception chain truncated at depth 16"); return; }
                var api = failure as Api.ApiException;
                lines.Add($"depth={depth} type={failure.GetType().FullName} hresult=0x{failure.HResult:X8}" +
                    (api == null ? "" : $" status={api.StatusCode} code={RedactDiagnosticText(api.ErrorCode)}"));
                lines.Add("message=" + RedactDiagnosticText(failure.Message));
                lines.Add("stack=" + RedactDiagnosticText(failure.StackTrace ?? "<not thrown>"));
                if (failure is AggregateException aggregate)
                    foreach (var inner in aggregate.InnerExceptions.Take(32)) Record(inner, depth + 1);
                else if (failure.InnerException != null) Record(failure.InnerException, depth + 1);
            }
            Record(exception, 0);
            AppendLines(fileName, lines, logDirectory);
        }
        catch { }
    }

    public static string RedactDiagnosticText(string? value)
    {
        // Exception messages may contain a complete URL with an unknown signing
        // parameter. Remove the entire URL rather than guessing its secret keys.
        var text = RedactCredentials(value, redactUrls: true);
        text = DiagnosticAuthorizationRegex().Replace(text, "${prefix}<redacted>");
        text = DiagnosticSecretRegex().Replace(text, "${prefix}<redacted>");
        return text.Length > 32768 ? text[..32768] + " <truncated>" : text;
    }

    public static void AppendLine(
        string fileName,
        string message,
        string? logDirectory = null,
        long maxBytes = DefaultMaxBytes,
        int archiveCount = 2)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return;

            fileName = Path.GetFileName(fileName);
            logDirectory ??= s_operationDirectory.Value ?? ResolveDefaultLogDirectory();

            var path = Path.Combine(logDirectory, fileName);
            var line = $"[{DateTime.Now:HH:mm:ss.fff}] {RedactDiagnosticText(message)}{Environment.NewLine}";

            Write(path, maxBytes, archiveCount, line);
        }
        catch
        {
        }
    }

    public static void AppendLines(
        string fileName,
        IEnumerable<string> messages,
        string? logDirectory = null,
        long maxBytes = DefaultMaxBytes,
        int archiveCount = 2)
    {
        try
        {
            AppendTimestampedLines(fileName, messages.Select(message => (DateTime.Now, message)), logDirectory, maxBytes, archiveCount);
        }
        catch
        {
        }
    }

    /// <summary>Appends lines stamped with when they were recorded, for callers that queue before writing.</summary>
    public static void AppendTimestampedLines(
        string fileName,
        IEnumerable<(DateTime RecordedAt, string Message)> entries,
        string? logDirectory = null,
        long maxBytes = DefaultMaxBytes,
        int archiveCount = 2) =>
        AppendTimestampedLinesCore(fileName, entries, logDirectory, maxBytes, archiveCount, waitForCompletion: false);

    // Explicit queued flushes retain their completion guarantee even on STA callers.
    internal static void AppendTimestampedLinesAndWait(
        string fileName,
        IEnumerable<(DateTime RecordedAt, string Message)> entries,
        string? logDirectory = null) =>
        AppendTimestampedLinesCore(fileName, entries, logDirectory, DefaultMaxBytes, 2, waitForCompletion: true);

    private static void AppendTimestampedLinesCore(
        string fileName,
        IEnumerable<(DateTime RecordedAt, string Message)> entries,
        string? logDirectory,
        long maxBytes,
        int archiveCount,
        bool waitForCompletion)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return;

            fileName = Path.GetFileName(fileName);
            logDirectory ??= s_operationDirectory.Value ?? ResolveDefaultLogDirectory();

            var path = Path.Combine(logDirectory, fileName);

            var lines = entries
                .Select(entry => $"[{entry.RecordedAt:HH:mm:ss.fff}] {RedactDiagnosticText(entry.Message)}{Environment.NewLine}")
                .ToArray();
            if (lines.Length == 0)
                return;

            Write(path, maxBytes, archiveCount, string.Concat(lines), waitForCompletion);
        }
        catch
        {
        }
    }

    public static string RedactSensitiveData(string? value) => RedactCredentials(value, redactUrls: false);

    private static string RedactCredentials(string? value, bool redactUrls)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        // Match JSON before URL or header replacements can consume a quote's escape character.
        var redacted = JsonSecretRegex().Replace(value, "${prefix}<redacted>${suffix}");
        if (redactUrls) redacted = DiagnosticUrlRegex().Replace(redacted, "<url redacted>");
        redacted = PlaybackUrlRedactor.RedactSignedCredentials(redacted);
        redacted = BearerTokenRegex().Replace(redacted, "$1<redacted>");
        redacted = QuerySecretRegex().Replace(redacted, match =>
        {
            string name;
            try { name = Uri.UnescapeDataString(match.Groups["name"].Value).ToLowerInvariant(); }
            catch (UriFormatException) { return match.Value; }
            return name is "access_token" or "refresh_token" or "profile_token" or "room_token" or "token" or
                "st" or "dt" or "jwt" or "password" or "secret" or "api_key" or "apikey" or "key"
                ? match.Groups["prefix"].Value + "<redacted>" : match.Value;
        });
        return redacted;
    }

    private static string ResolveDefaultLogDirectory()
    {
        var overrideDirectory = Environment.GetEnvironmentVariable(LogDirectoryEnvironmentVariable);
        return !string.IsNullOrWhiteSpace(overrideDirectory)
            ? Path.GetFullPath(overrideDirectory)
            : s_defaultDirectory.Value;
    }

    /// <summary>Waits up to <paramref name="timeout"/> for previously queued write attempts to finish.</summary>
    public static bool Flush(TimeSpan timeout)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(new PendingWrite(null, 0, 0, string.Empty, completion));
        return completion.Task.Wait(timeout);
    }

    private static void Write(string path, long maxBytes, int archiveCount, string text, bool waitForCompletion = false)
    {
        if (t_writeThrough && TryWriteThrough(path, maxBytes, archiveCount, text))
            return;
        var waitForFallback = t_writeThrough && Thread.CurrentThread.GetApartmentState() != ApartmentState.STA;
        TaskCompletionSource? completion = null;
        if (waitForCompletion || waitForFallback)
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        else if (Interlocked.Increment(ref s_bestEffortWrites) > MaxBestEffortWrites)
        {
            // Drop new best-effort lines when the disk stalls, not flushes or waiting crash writes.
            Interlocked.Decrement(ref s_bestEffortWrites);
            return;
        }

        Enqueue(new PendingWrite(path, maxBytes, archiveCount, text, completion));
        if (waitForCompletion)
            completion!.Task.GetAwaiter().GetResult();
        else if (waitForFallback)
            completion!.Task.Wait(s_writeThroughFallbackTimeout);
    }

    private static void Enqueue(PendingWrite entry)
    {
        // Even a flush must wait behind entries already dequeued by the worker.
        s_deferred.Enqueue(entry);
        if (Interlocked.Exchange(ref s_drainingDeferred, 1) == 0)
            ThreadPool.UnsafeQueueUserWorkItem(_ => DrainDeferred(), null);
    }

    private static bool TryWriteThrough(string path, long maxBytes, int archiveCount, string text)
    {
        // Not under s_gate: the worker may hold it for another file. A file the
        // worker is writing at this moment fails with a sharing violation and
        // falls back to the queue.
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            RotateIfNeeded(path, maxBytes, archiveCount);
            File.AppendAllText(path, text);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void DrainDeferred()
    {
        while (true)
        {
            while (s_deferred.TryDequeue(out var entry))
            {
                try
                {
                    if (entry.Path is { } path)
                    {
                        lock (s_gate)
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                            RotateIfNeeded(path, entry.MaxBytes, entry.ArchiveCount);
                            File.AppendAllText(path, entry.Text);
                        }
                    }
                }
                catch
                {
                }
                finally
                {
                    if (entry.Completion is { } completion) completion.SetResult();
                    else Interlocked.Decrement(ref s_bestEffortWrites);
                }
            }
            Volatile.Write(ref s_drainingDeferred, 0);
            // A line queued after the last dequeue but before the reset above
            // saw the drain flag still set; reclaim it rather than strand it.
            if (s_deferred.IsEmpty || Interlocked.Exchange(ref s_drainingDeferred, 1) != 0)
                return;
        }
    }

    private static void RotateIfNeeded(string path, long maxBytes, int archiveCount)
    {
        if (maxBytes <= 0 || archiveCount <= 0 || !File.Exists(path))
            return;

        var file = new FileInfo(path);
        if (file.Length < maxBytes)
            return;

        for (var i = archiveCount; i >= 1; i--)
        {
            var archived = $"{path}.{i}";
            if (i == archiveCount)
            {
                TryDelete(archived);
                continue;
            }

            var next = $"{path}.{i + 1}";
            if (File.Exists(archived))
            {
                TryDelete(next);
                File.Move(archived, next);
            }
        }

        File.Move(path, $"{path}.1", overwrite: true);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch { }
    }

    [GeneratedRegex(@"(Authorization:\s*Bearer\s+)[^\s,;]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"(?<prefix>[?&](?<name>[^=&\s]+)=)[^&\s]+", RegexOptions.CultureInvariant)]
    private static partial Regex QuerySecretRegex();

    // Consume escapes in pairs. A truncated string, even one ending in a lone backslash, is sensitive to EOF.
    [GeneratedRegex(@"(?<prefix>""(?:access_token|refresh_token|profile_token|token|st|dt|jwt|password|secret|api_key|apikey|key)""\s*:\s*"")(?:[^""\\]|\\[\s\S])*(?:(?<suffix>"")|\\?\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JsonSecretRegex();

    [GeneratedRegex(@"https?://[^\s<>""']+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DiagnosticUrlRegex();

    [GeneratedRegex(@"(?<prefix>Authorization:\s*(?:Basic|Bearer)\s+)[^\s,;]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DiagnosticAuthorizationRegex();

    [GeneratedRegex(@"(?<prefix>\b(?:access_token|refresh_token|profile_token|room_token|token|st|dt|jwt|password|secret|api_key|apikey)\s*[:=]\s*)[^\s,;]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DiagnosticSecretRegex();
}
