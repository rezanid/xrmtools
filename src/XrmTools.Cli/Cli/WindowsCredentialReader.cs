using System.Runtime.InteropServices;
using XrmTools.Connections;

namespace XrmTools.Cli;

internal static class WindowsCredentialReader
{
    private const uint GenericCredential = 1;
    private const int ErrorNotFound = 1168;

    public static string? ReadPassword(string target)
    {
        if (!OperatingSystem.IsWindows())
            throw new ConnectionConfigurationException("Windows Credential Manager references require Windows.");

        if (!CredRead(target, GenericCredential, 0, out var buffer))
        {
            if (Marshal.GetLastPInvokeError() == ErrorNotFound)
                return null;
            throw new ConnectionConfigurationException("Could not read the secret from Windows Credential Manager.");
        }

        try
        {
            var credential = Marshal.PtrToStructure<Credential>(buffer);
            if (credential.BlobSize == 0)
                return null;
            if (credential.Blob == IntPtr.Zero || credential.BlobSize > 2560 || credential.BlobSize % sizeof(char) != 0)
                throw InvalidPassword();
            var password = Marshal.PtrToStringUni(credential.Blob, (int)credential.BlobSize / sizeof(char))?.TrimEnd('\0');
            if (password?.Contains('\0') == true)
                throw InvalidPassword();
            return password;
        }
        finally
        {
            CredFree(buffer);
        }
    }

    private static ConnectionConfigurationException InvalidPassword() =>
        new("The Windows generic credential must contain a text password.");

    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint BlobSize;
        public IntPtr Blob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern void CredFree(IntPtr buffer);
}
