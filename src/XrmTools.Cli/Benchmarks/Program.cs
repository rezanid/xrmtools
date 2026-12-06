using BenchmarkDotNet.Running;
using XrmTools.Cli.Benchmarks;

if (args is ["--explorer-worker", var metricsPipe, var scale, var delay])
    await ExplorerBenchmarkWorker.RunAsync(metricsPipe, int.Parse(scale), int.Parse(delay));
else
    BenchmarkSwitcher.FromAssembly(typeof(RelayBenchmarks).Assembly).Run(args);
