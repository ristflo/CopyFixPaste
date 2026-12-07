using System.Runtime.InteropServices;
using System.Text;

namespace CopyFixPaste.Services;

internal interface ICredentialStore
{
    string? Get(string id);
    void Set(string id, string secret);
    void Delete(string id);
}

/// <summary>Per-provider secrets in Windows Credential Manager (user scoped, not roaming).</summary>
internal sealed class WindowsCredentialStore : ICredentialStore
{
    private const string Prefix = "CopyFixPaste/";
    private const int CRED_TYPE_GENERIC = 1;
    private const int CRED_PERSIST_LOCAL_MACHINE = 2;
    private const int ERROR_NOT_FOUND = 1168;

    public string? Get(string id)
    {
        if (!CredRead(Prefix + id, CRED_TYPE_GENERIC, 0, out var ptr)) return null;
        try
        {
            var cred = Marshal.PtrToStructure<CREDENTIAL>(ptr);
            if (cred.CredentialBlob == IntPtr.Zero || cred.CredentialBlobSize == 0) return null;
            var bytes = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
            return Encoding.Unicode.GetString(bytes);
        }
        finally
        {
            CredFree(ptr);
        }
    }

    public void Set(string id, string secret)
    {
        var bytes = Encoding.Unicode.GetBytes(secret);
        var blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var cred = new CREDENTIAL
            {
                Type = CRED_TYPE_GENERIC,
                TargetName = Prefix + id,
                CredentialBlobSize = bytes.Length,
                CredentialBlob = blob,
                Persist = CRED_PERSIST_LOCAL_MACHINE,
                UserName = Environment.UserName,
            };
            if (!CredWrite(ref cred, 0))
                throw new InvalidOperationException($"Could not save the credential (Win32 error {Marshal.GetLastWin32Error()}).");
        }
        finally
        {
            Zero(blob, bytes.Length);
            Marshal.FreeHGlobal(blob);
        }
    }

    public void Delete(string id)
    {
        if (!CredDelete(Prefix + id, CRED_TYPE_GENERIC, 0))
        {
            int error = Marshal.GetLastWin32Error();
            if (error != ERROR_NOT_FOUND)
                throw new InvalidOperationException($"Could not delete the credential (Win32 error {error}).");
        }
    }

    private static void Zero(IntPtr ptr, int length)
    {
        for (int i = 0; i < length; i++) Marshal.WriteByte(ptr, i, 0);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIAL
    {
        public int Flags;
        public int Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref CREDENTIAL credential, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, int type, int flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}

/// <summary>Decides where a plaintext key from an older settings file belongs.</summary>
internal static class CredentialMigration
{
    /// <summary>
    /// Returns the provider credential id the key can be identified with by its format, or null when
    /// it is ambiguous and the user has to decide. The provider selected in settings is deliberately
    /// not used: the single shared key may have been entered for a different provider.
    /// </summary>
    public static string? Identify(string key)
    {
        var k = key.Trim();
        if (k.StartsWith("sk-ant-", StringComparison.Ordinal)) return Configuration.CredentialIds.Anthropic;
        if (k.StartsWith("AIza", StringComparison.Ordinal)) return Configuration.CredentialIds.Gemini;
        return null;
    }
}
