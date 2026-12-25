using System.ComponentModel;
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
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"The command took longer than {timeout}.", ex);
        }
        finally
        {
            // Still running only when it was cancelled, took too long or could not be read.
            if (!process.HasExited) await StopAsync(process).ConfigureAwait(false);
        }
    }

    /// <summary>Stops the command and what it started. A failure here must not hide why it was stopped.</summary>
    private static async Task StopAsync(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException or TimeoutException)
        {
        }
    }
}
