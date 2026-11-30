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
    return await composition.CreateApplication().RunAsync(args, Console.Out, Console.Error, cancellation.Token);
}
finally
{
    Console.CancelKeyPress -= onCancel;
}
