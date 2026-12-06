# Explorer table expansion across processes

Run on Windows with the .NET 11 SDK and .NET Framework 4.8 runtime. From the `XrmTools.Cli` directory in PowerShell:

```powershell
dotnet build Benchmarks/XrmTools.Cli.Benchmarks.csproj -c Release
dotnet build Benchmarks/FrameworkClient/XrmTools.Explorer.FrameworkBenchmark.csproj -c Release
$worker = (Resolve-Path Benchmarks/bin/Release/net11.0/XrmTools.Cli.Benchmarks.dll).Path
$client = (Resolve-Path Benchmarks/FrameworkClient/bin/Release/net48/XrmTools.Explorer.FrameworkBenchmark.exe).Path
$dotnet = (Get-Command dotnet).Source
foreach ($scale in 1, 10) {
    foreach ($delay in 0, 20) {
        & $client $dotnet $worker $scale $delay
        if ($LASTEXITCODE -ne 0) { throw "Benchmark exited with code $LASTEXITCODE." }
    }
}
```

The .NET Framework console host runs the VSIX backend client and Web API transport source against a warm .NET 11 worker running the production backend server. The worker replaces Dataverse HTTP responses and token acquisition with offline fixtures. Scale 1 gives 100 columns, 10 relationships, one key, 10 forms, and 20 views. Scale 10 multiplies those counts by ten, except for the single key.

Both paths issue the same three parallel HTTP requests inside the worker. Parallel relays return projected table metadata plus the raw forms and views responses over three pipes. The combined backend returns a typed result over one pipe. The host checks that both paths return identical data before measuring.

After 80 warm-up operations per path, the host measures 600 operations per path and alternates the order of the measurement blocks. The clock stops when the Framework client has the usable data. Managed allocation deltas come from the Framework AppDomain and the worker process. These are allocated bytes per expansion. UI rendering, process startup, live authentication, and network latency are outside the measurement.
