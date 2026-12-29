namespace Multiplex.Web.Services.Delta;

/// <summary>
/// The one turn every single-page Delta visit takes: trip pages (#512) and booking hand-offs (#516). While the
/// server-wide shield pause runs no page opens, and a refusal starts it, as a refused search does (#509). Pages open one
/// at a time, at least <see cref="MinimumGap"/> after the last one ended, so many calls at once do not load Delta rapidly.
/// </summary>
public sealed class DeltaPageTurn(DeltaShieldPause pause, TimeProvider clock)
{
    public static readonly TimeSpan MinimumGap = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _turn = new(1, 1);
    private DateTimeOffset? _lastEnded;

    public async Task<T> RunAsync<T>(Func<Task<T>> open, CancellationToken ct)
    {
        await _turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_lastEnded is { } ended && clock.GetUtcNow() - ended < MinimumGap)
                await Task.Delay(MinimumGap - (clock.GetUtcNow() - ended), clock, ct).ConfigureAwait(false);
            // Checked after the wait, so a pause that began meanwhile holds.
            if (pause.Until is { } until)
                throw new DeltaPageException(
                    $"Delta's bot shield refused this server's browser a short while ago, so it opens no Delta page until {DeltaShieldPause.Utc(until)}. " +
                    "Nothing was sent to Delta.") { ShieldRefused = true };
            try
            {
                return await open().ConfigureAwait(false);
            }
            catch (DeltaPageException e) when (e.ShieldRefused)
            {
                var resume = pause.Start();
                var paused = $"This server opens no Delta page until {DeltaShieldPause.Utc(resume)}.";
                throw new DeltaPageException(e.KeepMessage
                    ? $"{e.Message} {paused}"
                    : $"Delta's bot shield refused the server's browser. {paused} Do not retry before then.")
                    { ShieldRefused = true, KeepMessage = e.KeepMessage };
            }
            finally
            {
                _lastEnded = clock.GetUtcNow();
            }
        }
        finally
        {
            _turn.Release();
        }
    }
}
