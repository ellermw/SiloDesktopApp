using System.Security.Cryptography;
using System.Text;

namespace SiloPlayer.Core.Services.DirectConnections;

/// <summary>Makes sure only one app instance per server identity and account enrolls. A seam for tests.</summary>
public interface IDirectConnectionInstanceLock
{
    /// <summary>The held lock, released on dispose, or null when another instance holds it. Never waits for it.</summary>
    IDisposable? TryAcquire(string serverId, string accountId);
}

/// <summary>
/// A named mutex per server identity and account in the session's <c>Local\</c> namespace. The name carries a SHA-256 of the two
/// ids, never the ids themselves. A mutex belongs to the thread that took it, and the service's loop moves between pool threads, so
/// each held mutex is taken and released by a small dedicated thread that does nothing else. When an instance ends without
/// releasing, Windows abandons the mutex and the next instance takes it.
/// </summary>
public sealed class NamedMutexDirectConnectionInstanceLock : IDirectConnectionInstanceLock
{
    public const string NamePrefix = @"Local\SiloPlayer.DirectConnection.";
    public static NamedMutexDirectConnectionInstanceLock Instance { get; } = new();

    /// <summary>The mutex name: the prefix and the first 128 bits of SHA-256 over both ids, so the name reveals neither.</summary>
    public static string MutexName(string serverId, string accountId)
    {
        if (string.IsNullOrEmpty(serverId) || string.IsNullOrEmpty(accountId)) throw new ArgumentException("A server identity and an account are required.");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(serverId.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + serverId + "\n" + accountId));
        return NamePrefix + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    public IDisposable? TryAcquire(string serverId, string accountId)
    {
        var holder = new Holder(MutexName(serverId, accountId));
        return holder.Acquired ? holder : null;
    }

    private sealed class Holder : IDisposable
    {
        private readonly ManualResetEventSlim _decided = new();
        private readonly ManualResetEventSlim _release = new();
        private int _disposed;
        public bool Acquired { get; private set; }

        public Holder(string name)
        {
            var thread = new Thread(() => Own(name)) { IsBackground = true, Name = "SiloPlayer direct connection lock" };
            thread.Start();
            _decided.Wait();
            _decided.Dispose();
            if (!Acquired) _release.Dispose();
        }

        private void Own(string name)
        {
            Mutex? mutex = null;
            try
            {
                mutex = new Mutex(initiallyOwned: false, name);
                try { Acquired = mutex.WaitOne(0); }
                catch (AbandonedMutexException) { Acquired = true; } // The previous holder ended without releasing it.
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
            {
                Acquired = false; // Another user's object of that name: stay on the regular path.
            }
            if (!Acquired)
            {
                mutex?.Dispose();
                _decided.Set();
                return;
            }
            _decided.Set();
            _release.Wait();
            _release.Dispose();
            mutex!.ReleaseMutex();
            mutex.Dispose();
        }

        public void Dispose()
        {
            if (!Acquired || Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _release.Set();
        }
    }
}
