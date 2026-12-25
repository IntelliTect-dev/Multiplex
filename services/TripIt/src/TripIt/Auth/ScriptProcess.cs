using System.Diagnostics;

namespace TripIt.Auth;

/// <summary>
/// Runs a command to its end while reading what it writes: a command whose output nobody reads waits for ever once the
/// pipe is full (#535). A command that is cancelled, or takes too long, is stopped with everything it started.
/// </summary>
internal static class ScriptProcess
{
    /// <param name="start">What to run; its output is redirected here.</param>
    /// <param name="timeout">How long it may take; null for as long as it needs.</param>
    /// <param name="ct">Stops the command.</param>
    /// <returns>The exit code and what the command wrote to its error output.</returns>
    /// <exception cref="TimeoutException">The command took longer than <paramref name="timeout"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public static async Task<(int ExitCode, string Error)> RunAsync(ProcessStartInfo start, TimeSpan? timeout, CancellationToken ct)
    {
        start.UseShellExecute = false;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start: {start.FileName}");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout is { } limit) stop.CancelAfter(limit);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(stop.Token);
            var error = process.StandardError.ReadToEndAsync(stop.Token);
            await Task.WhenAll(output, error, process.WaitForExitAsync(stop.Token)).ConfigureAwait(false);
            return (process.ExitCode, await error.ConfigureAwait(false));
        }
        catch (OperationCanceledException ex)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } // it has just ended
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException($"The command took longer than {timeout}.", ex);
        }
    }
}
