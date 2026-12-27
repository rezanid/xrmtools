using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace XrmTools.Cli;

internal static partial class CliStandardOutput
{
    internal static TextWriter Open(bool redirected)
    {
        if (!redirected)
            return Console.Out;

        var handle = OperatingSystem.IsWindows() ? GetStdHandle(-11) : 1;
        if (handle == 0 || handle == -1)
            return Console.Out;

        // Console's redirected stream can discard broken-pipe errors. Use the
        // process-owned handle directly so an incomplete export cannot report success.
        return new StreamWriter(new FileStream(new SafeFileHandle(handle, ownsHandle: false), FileAccess.Write, 1),
            new UTF8Encoding(false), bufferSize: 4096);
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetStdHandle(int standardHandle);
}
