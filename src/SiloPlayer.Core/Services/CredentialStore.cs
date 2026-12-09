using System.Runtime.InteropServices;
using System.Text;
using System.ComponentModel;

namespace SiloPlayer.Core.Services;

public class CredentialStore : ICredentialStore
{
    private const string CredentialPrefix = "SiloPlayer:";
    private const int ErrorNotFound = 1168;

    public void SaveCredential(string serverUrl, string key, string value)
    {
        var targetName = $"{CredentialPrefix}{serverUrl}:{key}";
        var credentialBlob = Encoding.UTF8.GetBytes(value);

        var credential = new NativeMethods.CREDENTIAL
        {
            Type = NativeMethods.CRED_TYPE_GENERIC,
            TargetName = targetName,
            CredentialBlobSize = (uint)credentialBlob.Length,
            CredentialBlob = Marshal.AllocHGlobal(credentialBlob.Length),
            Persist = NativeMethods.CRED_PERSIST_LOCAL_MACHINE,
            UserName = key
        };

        try
        {
            Marshal.Copy(credentialBlob, 0, credential.CredentialBlob, credentialBlob.Length);
            if (!NativeMethods.CredWrite(ref credential, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows Credential Manager could not save the credential.");
        }
        finally
        {
            Marshal.FreeHGlobal(credential.CredentialBlob);
        }
    }

    public string? LoadCredential(string serverUrl, string key)
    {
        var targetName = $"{CredentialPrefix}{serverUrl}:{key}";
        if (!NativeMethods.CredRead(targetName, NativeMethods.CRED_TYPE_GENERIC, 0, out var credentialPtr))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound)
                return null;
            throw new Win32Exception(error, "Windows Credential Manager could not read the credential.");
        }
        try
        {
            var credential = Marshal.PtrToStructure<NativeMethods.CREDENTIAL>(credentialPtr);
            if (credential.CredentialBlobSize == 0)
                return null;
            var blob = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, blob, 0, blob.Length);
            return Encoding.UTF8.GetString(blob);
        }
        finally
        {
            NativeMethods.CredFree(credentialPtr);
        }
    }

    public void DeleteCredential(string serverUrl, string key)
    {
        var targetName = $"{CredentialPrefix}{serverUrl}:{key}";
        if (!NativeMethods.CredDelete(targetName, NativeMethods.CRED_TYPE_GENERIC, 0))
        {
            var error = Marshal.GetLastWin32Error();
            if (error != ErrorNotFound)
                throw new Win32Exception(error, "Windows Credential Manager could not delete the credential.");
        }
    }

    public void DeleteAllForServer(string serverUrl)
    {
        DeleteCredential(serverUrl, "access_token");
        DeleteCredential(serverUrl, "refresh_token");
        DeleteCredential(serverUrl, "profile_id");
        DeleteCredential(serverUrl, "profile_token");
        // Every account's direct-connection node key for each server identity this address reached (DirectConnectionNodeKeyStore),
        // then the address's record of them. Last, so a vault that cannot list entries still loses the sign-in above.
        var identities = DirectConnections.DirectConnectionNodeKeyStore.ReadIdentities(
            LoadCredential(serverUrl, DirectConnections.DirectConnectionNodeKeyStore.ServerIdentityKey));
        foreach (var serverId in identities)
        {
            var scope = DirectConnections.DirectConnectionNodeKeyStore.ServerScope(serverId);
            DeleteAllWithPrefix($"{CredentialPrefix}{scope}:{DirectConnections.DirectConnectionNodeKeyStore.KeyNamePrefix}");
        }
        DeleteCredential(serverUrl, DirectConnections.DirectConnectionNodeKeyStore.ServerIdentityKey);
    }

    /// <summary>
    /// Uninstall: removes every Silo sign-in entry (generic credentials named "SiloPlayer:…") of the
    /// calling Windows account. Credential Manager is per account; another account's entries are
    /// neither visible nor removable from here.
    /// </summary>
    public static int DeleteAllSiloCredentials() => DeleteAllWithPrefix(CredentialPrefix);

    internal static int DeleteAllWithPrefix(string prefix)
    {
        if (prefix.Length < 4 || !prefix.EndsWith(':') || prefix.Contains('*'))
            throw new ArgumentException("A specific credential name prefix is required.", nameof(prefix));
        if (!NativeMethods.CredEnumerate(prefix + "*", 0, out var count, out var list))
        {
            var error = Marshal.GetLastWin32Error();
            return error == ErrorNotFound ? 0 : throw new Win32Exception(error, "Windows Credential Manager could not list the credentials.");
        }
        var names = new List<string>();
        try
        {
            for (var i = 0; i < count; i++)
            {
                var credential = Marshal.PtrToStructure<NativeMethods.CREDENTIAL>(Marshal.ReadIntPtr(list, i * IntPtr.Size));
                if (credential.Type == NativeMethods.CRED_TYPE_GENERIC && credential.TargetName?.StartsWith(prefix, StringComparison.Ordinal) == true)
                    names.Add(credential.TargetName);
            }
        }
        finally { NativeMethods.CredFree(list); }
        return names.Count(name => NativeMethods.CredDelete(name, NativeMethods.CRED_TYPE_GENERIC, 0));
    }

    private static class NativeMethods
    {
        public const int CRED_TYPE_GENERIC = 1;
        public const int CRED_PERSIST_LOCAL_MACHINE = 2;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct CREDENTIAL
        {
            public int Flags;
            public int Type;
            public string TargetName;
            public string Comment;
            public long LastWritten;
            public uint CredentialBlobSize;
            public IntPtr CredentialBlob;
            public int Persist;
            public int AttributeCount;
            public IntPtr Attributes;
            public string TargetAlias;
            public string UserName;
        }

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool CredWrite(ref CREDENTIAL credential, int flags);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool CredRead(string targetName, int type, int flags, out IntPtr credential);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern void CredFree(IntPtr credential);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool CredDelete(string targetName, int type, int flags);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CredEnumerateW")]
        public static extern bool CredEnumerate(string filter, int flags, out int count, out IntPtr credentials);
    }
}
