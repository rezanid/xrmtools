using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

internal static class RenderProbe
{
    private static int Main(string[] args)
    {
        var fixtureAssembly = Assembly.LoadFrom(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "XrmTools.Tests.exe"));
        var fixture = fixtureAssembly.GetType("XrmTools.Tests.Xrm.Generators.PluginStepsTemplateTests", true);
        var flags = BindingFlags.Static | BindingFlags.NonPublic;
        var makeModel = fixture.GetMethod("BuildModelWithTwoUpdateSteps", flags);
        var render = fixture.GetMethod("RenderPlugin", flags);
        if (makeModel == null || render == null) throw new InvalidOperationException("Synthetic fixture methods not found.");
        var allocatedMethod = typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread", BindingFlags.Public | BindingFlags.Static);
        var model = makeModel.Invoke(null, null);
        var watch = Stopwatch.StartNew();
        long startAllocated = Allocated(allocatedMethod);
        var first = (string)render.Invoke(null, new[] { model });
        long coldAllocated = Allocated(allocatedMethod) - startAllocated;
        watch.Stop();
        double coldMs = watch.Elapsed.TotalMilliseconds;
        const int count = 30;
        startAllocated = Allocated(allocatedMethod);
        watch.Restart();
        for (int i = 0; i < count; i++)
        {
            var actual = (string)render.Invoke(null, new[] { model });
            if (!string.Equals(first, actual, StringComparison.Ordinal))
                throw new InvalidOperationException("Synthetic rendering was not deterministic.");
        }
        watch.Stop();
        var allocated = Allocated(allocatedMethod) - startAllocated;
        var bytes = new UTF8Encoding(false).GetBytes(first);
        File.WriteAllBytes(args[0], bytes);
        using (var sha = SHA256.Create())
        {
            Console.WriteLine("sha256={0}", BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant());
        }
        Console.WriteLine("bytes={0} cold_ms={1:F2} cold_thread_alloc={2} warm_mean_ms={3:F2} warm_mean_thread_alloc={4} runs={5}",
            bytes.Length, coldMs, allocatedMethod == null ? -1 : coldAllocated,
            watch.Elapsed.TotalMilliseconds / count, allocatedMethod == null ? -1 : allocated / count, count);
        return 0;
    }

    private static long Allocated(MethodInfo method)
    {
        return method == null ? 0 : (long)method.Invoke(null, null);
    }
}
