using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Multiplex.Secrets;

/// <summary>
/// The machine's own Bitwarden Secrets Manager access, kept in Windows Credential Manager (#472), which encrypts it with
/// DPAPI for the signed-in Windows account. One generic credential, <see cref="DefaultTarget"/>: its user name is
/// <c>&lt;organization id&gt;</c> or <c>&lt;organization id&gt;/&lt;project id&gt;</c>, its password the access token.
/// A scheduled task running as the same account reads it with no prompt.
/// </summary>
/// <remarks>
/// The ScoopBucket bootstrap writes it on a new machine; by hand:
/// <c>cmdkey /generic:Multiplex:BitwardenSecretsManager /user:&lt;organization id&gt; /pass</c> (cmdkey then asks for
/// the token, so it never lands in the shell history).
/// </remarks>
public static class MachineBitwardenAccess
{
    /// <summary>The Credential Manager target every Multiplex module and updater reads.</summary>
    public const string DefaultTarget = "Multiplex:BitwardenSecretsManager";

    /// <summary>The machine's access, or null when there is no entry.</summary>
    /// <exception cref="SecretVaultException">The entry exists but its user name is not an organization id (and project id).</exception>
    [SupportedOSPlatform("windows")]
    public static BitwardenAccess? Read(string target = DefaultTarget)
    {
        if (!CredRead(target, CredTypeGeneric, 0, out var handle))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound) return null;
            throw new SecretVaultException($"Windows Credential Manager could not read '{target}' (error {error}).");
        }
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(handle);
            var user = Marshal.PtrToStringUni(credential.UserName);
            var token = credential.CredentialBlobSize == 0
                ? ""
                : Encoding.Unicode.GetString(ReadBlob(credential.CredentialBlob, (int)credential.CredentialBlobSize));
            if (!BitwardenAccess.TryParseScope(user, out var organization, out var project))
            {
                throw new SecretVaultException(
                    $"The Credential Manager entry '{target}' must have the Bitwarden organization id as its user name " +
                    "(or <organization id>/<project id>).");
            }
            if (string.IsNullOrWhiteSpace(token))
                throw new SecretVaultException($"The Credential Manager entry '{target}' holds no access token.");
            return new BitwardenAccess(token, organization, project);
        }
        finally
        {
            CredFree(handle);
        }
    }

    /// <summary>Stores <paramref name="access"/> as the machine's entry, replacing any there.</summary>
    [SupportedOSPlatform("windows")]
    public static void Write(BitwardenAccess access, string target = DefaultTarget)
    {
        ArgumentNullException.ThrowIfNull(access);
        var blob = Encoding.Unicode.GetBytes(access.AccessToken);
        var blobHandle = Marshal.AllocHGlobal(blob.Length);
        var targetHandle = Marshal.StringToHGlobalUni(target);
        var userHandle = Marshal.StringToHGlobalUni(access.Scope);
        try
        {
            Marshal.Copy(blob, 0, blobHandle, blob.Length);
            var credential = new Credential
            {
                Type = CredTypeGeneric,
                TargetName = targetHandle,
                UserName = userHandle,
                CredentialBlob = blobHandle,
                CredentialBlobSize = (uint)blob.Length,
                Persist = CredPersistLocalMachine,
            };
            if (!CredWrite(ref credential, 0))
                throw new SecretVaultException($"Windows Credential Manager could not write '{target}' (error {Marshal.GetLastWin32Error()}).");
        }
        finally
        {
            Array.Clear(blob);
            Marshal.FreeHGlobal(blobHandle);
            Marshal.FreeHGlobal(targetHandle);
            Marshal.FreeHGlobal(userHandle);
        }
    }

    /// <summary>Removes the machine's entry; true when there was one.</summary>
    [SupportedOSPlatform("windows")]
    public static bool Delete(string target = DefaultTarget)
    {
        if (CredDelete(target, CredTypeGeneric, 0)) return true;
        var error = Marshal.GetLastWin32Error();
        return error == ErrorNotFound ? false
            : throw new SecretVaultException($"Windows Credential Manager could not remove '{target}' (error {error}).");
    }

    private static byte[] ReadBlob(IntPtr blob, int size)
    {
        var bytes = new byte[size];
        Marshal.Copy(blob, bytes, 0, size);
        return bytes;
    }

    private const int CredTypeGeneric = 1;
    private const int CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags;
        public int Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref Credential credential, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, int type, int flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
