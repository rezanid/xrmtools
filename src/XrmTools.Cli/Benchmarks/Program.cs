using BenchmarkDotNet.Running;
using XrmTools.Cli.Benchmarks;

if (args is ["--explorer-worker", var metricsPipe, var scale, var delay])
    await ExplorerBenchmarkWorker.RunAsync(metricsPipe, int.Parse(scale), int.Parse(delay));
else if (args is ["--output-worker", var implementation, var format, var rows])
    await CliOutputBenchmarkWorker.RunAsync(implementation, format, int.Parse(rows));
else if (args is ["--output-startup", var executable, .. var command])
    await CliOutputBenchmarkWorker.MeasureStartupAsync(executable, command);
else
    BenchmarkSwitcher.FromAssembly(typeof(RelayBenchmarks).Assembly).Run(args);
