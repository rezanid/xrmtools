using XrmTools.Cli;

using var cancellation = new CancellationTokenSource();
ConsoleCancelEventHandler onCancel = (_, args) =>
{
    args.Cancel = true;
    cancellation.Cancel();
};
Console.CancelKeyPress += onCancel;
try
{
    using var composition = new CliComposition();
    var redirected = Console.IsOutputRedirected;
    return await composition.CreateApplication().RunAsync(args, CliStandardOutput.Open(redirected),
        Console.Error, cancellation.Token, redirected);
}
finally
{
    Console.CancelKeyPress -= onCancel;
}
