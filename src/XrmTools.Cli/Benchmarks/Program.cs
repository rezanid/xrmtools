using BenchmarkDotNet.Running;
using XrmTools.Cli.Benchmarks;

BenchmarkSwitcher.FromAssembly(typeof(RelayBenchmarks).Assembly).Run(args);
