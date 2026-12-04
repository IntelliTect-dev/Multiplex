using TripIt;
using TripIt.Tools;

namespace TripIt.PowerShell;

/// <summary>
/// The composition root: one <see cref="TripItClient"/> per process (per session store), wrapped
/// in the <see cref="TripItOperations"/> the cmdlets use. No cmdlet touches the client itself.
/// </summary>
internal static class TripItConnection
{
    private static readonly object s_gate = new();
    private static TripItOperations? s_cached;
    private static string? s_cachedStoreLocation;

    public static TripItOperations OperationsFor(string? storeLocation)
    {
        lock (s_gate)
        {
            if (s_cached is null || s_cachedStoreLocation != storeLocation)
            {
                var store = TripItCmdletBase.ResolveStore(storeLocation);
                s_cached = new TripItOperations(new TripItClient(new LocalSessionProvider(store)));
                s_cachedStoreLocation = storeLocation;
            }
            return s_cached;
        }
    }
}
