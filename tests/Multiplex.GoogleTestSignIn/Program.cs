namespace Multiplex.GoogleTestSignIn;

/// <summary>The entry point; a named class (not top-level statements) so it never clashes with the web app's <c>Program</c> in the tests.</summary>
internal static class EntryPoint
{
    public static async Task<int> Main(string[] args)
    {
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true; // let the sign-in close its browser with Browser.close
            cancel.Cancel();
        };
        try
        {
            return await Cli.RunAsync(args, CliHost.ForThisMachine(), cancel.Token);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Cancelled. Nothing was saved.");
            return 130;
        }
    }
}
