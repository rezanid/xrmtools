using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

public static class StartupHook
{
    private static readonly object Gate = new object();
    private static readonly HashSet<string> Names = new HashSet<string>(StringComparer.Ordinal);

    public static void Initialize()
    {
        var path = Environment.GetEnvironmentVariable("XRMTOOLS_G1C_ASSEMBLY_LOG");
        if (string.IsNullOrEmpty(path)) throw new InvalidOperationException("Assembly log path is required.");
        AppDomain.CurrentDomain.AssemblyLoad += (_, args) =>
        {
            lock (Gate) Names.Add(args.LoadedAssembly.GetName().Name ?? "");
        };
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            lock (Gate) Names.Add(assembly.GetName().Name ?? "");
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            lock (Gate) File.WriteAllLines(path, Names.OrderBy(n => n, StringComparer.Ordinal));
            using var process = Process.GetCurrentProcess();
            process.Refresh();
            File.WriteAllText(path + ".memory.json", "{\"privateBytes\":" + process.PrivateMemorySize64 +
                ",\"peakWorkingSetBytes\":" + process.PeakWorkingSet64 +
                ",\"managedBytes\":" + GC.GetTotalMemory(false) + "}");
        };
    }
}
