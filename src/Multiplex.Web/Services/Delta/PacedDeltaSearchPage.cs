using Multiplex.Sites.Delta.Shop;

namespace Multiplex.Web.Services.Delta;

/// <summary>
/// Paces the server's Delta searches (#509). Delta stops answering after about ten rapid searches (error
/// <c>SFAF052_444</c>), so every search on this server, of any kind (search, price calendar, flexible dates) and for
/// any person, waits at least <see cref="MinimumGap"/> after the one before, and at most <see cref="MaxPerWindow"/>
/// run in any <see cref="Window"/>. A search past that cap is refused at once with the time the next may run. When
/// Delta refuses a search, every Delta search is refused until <see cref="CoolDown"/> has passed: nothing retries.
/// </summary>
public sealed class PacedDeltaSearchPage(IDeltaSearchPage inner, TimeProvider clock) : IDeltaSearchPage
{
    public static readonly TimeSpan MinimumGap = TimeSpan.FromSeconds(30);
    public const int MaxPerWindow = 6;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan CoolDown = TimeSpan.FromMinutes(30);

    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly Queue<DateTimeOffset> _recent = new();
    private DateTimeOffset? _coolUntil;
    private DateTimeOffset? _lastEnded;

    public async Task<DeltaPageAnswer> ReadAsync(FlightSearch search, DeltaPageView view, DeltaPageProfile? profile, CancellationToken ct)
    {
        // What Delta's form cannot take is refused before it uses up a search.
        DeltaFormPlan.For(search, view);
        await _turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RefuseWhileCooling();
            var now = clock.GetUtcNow();
            while (_recent.Count > 0 && now - _recent.Peek() >= Window) _recent.Dequeue();
            if (_recent.Count >= MaxPerWindow)
                throw new DeltaPageException(
                    $"Delta limits rapid searches, so this server runs at most {MaxPerWindow} Delta searches in {Window.TotalMinutes:0} minutes. " +
                    $"The next may run at {Utc(_recent.Peek() + Window)}. Nothing was sent to Delta. Search fewer dates: the price calendar covers about five weeks in one search.");
            // The gap runs from the end of the last search, so Delta sees a real pause between them.
            if (_lastEnded is { } ended && now - ended < MinimumGap)
                await Task.Delay(MinimumGap - (now - ended), clock, ct).ConfigureAwait(false);

            _recent.Enqueue(clock.GetUtcNow());
            try
            {
                var answer = await inner.ReadAsync(search, view, profile, ct).ConfigureAwait(false);
                _lastEnded = clock.GetUtcNow();
                return answer;
            }
            catch (Exception e) when (e is not DeltaPageException { ShieldRefused: true })
            {
                _lastEnded = clock.GetUtcNow();
                throw;
            }
            catch (DeltaPageException e) when (e.ShieldRefused)
            {
                _lastEnded = clock.GetUtcNow();
                _coolUntil = clock.GetUtcNow() + CoolDown;
                throw new DeltaPageException(
                    $"Delta's bot shield refused the search (its limit on rapid searches; its page calls this error SFAF052_444). This server sends Delta no more searches until {Utc(_coolUntil.Value)}. " +
                    "Do not retry before then.") { ShieldRefused = true };
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    private void RefuseWhileCooling()
    {
        if (_coolUntil is { } until && clock.GetUtcNow() < until)
            throw new DeltaPageException(
                $"Delta's bot shield refused a search a short while ago (its limit on rapid searches; its page calls this error SFAF052_444). This server sends Delta no searches until {Utc(until)}. " +
                "Nothing was sent to Delta.") { ShieldRefused = true };
    }

    private static string Utc(DateTimeOffset time) => time.UtcDateTime.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) + " UTC";
}
