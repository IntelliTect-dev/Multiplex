using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol;
using Multiplex.Server.Auth;
using Multiplex.Server.Identity;
using Multiplex.Server.SignIn;
using Multiplex.Web.Services.GoogleTakeout;
using Multiplex.Web.Services.TripIt;
using TripIt.Tools;

namespace Multiplex.Web.Jobs;

/// <summary>A person's hourly TripIt job (#568): the account it acts for, and what it remembers between runs.</summary>
/// <param name="Skipped">The skipped plans already reported, each with its reason, so each is reported once.</param>
/// <param name="Error">The last run's failure, already reported; null after a good run.</param>
/// <param name="Unsent">Messages the phone did not take, sent first at the next run.</param>
public sealed record TripItMisfiledJobState(string Account, DateTimeOffset? LastRun = null, string? LastResult = null,
    IReadOnlyList<string>? Skipped = null, string? Error = null, IReadOnlyList<string>? Unsent = null);

/// <summary>
/// Who turned the hourly TripIt job on. It holds no secret, but the plans' names are personal, so each person's file is Data
/// Protection-encrypted and bound to them, at <c>DataPath\users\{owner}\jobs\tripit-misfiled.bin</c>. No file: turned off.
/// </summary>
public sealed class TripItMisfiledJobStore(IDataProtectionProvider provider, SignInPaths paths)
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly IDataProtector _protector = provider.CreateProtector("Multiplex.Jobs.TripItMisfiled.v1");

    private string FileOf(string owner) => Path.Combine(paths.UserDirectory(owner), "jobs", "tripit-misfiled.bin");

    /// <summary>Everyone who has it turned on. A folder that is no person's is passed over.</summary>
    public IReadOnlyList<string> Owners() => Directory.Exists(paths.UsersDirectory)
        ? [.. Directory.GetDirectories(paths.UsersDirectory).Select(d => Path.GetFileName(d)!).Where(o => IsOwner(o) && File.Exists(FileOf(o)))]
        : [];

    private static bool IsOwner(string folder)
    {
        try
        {
            return SignInPaths.CheckOwner(folder) == folder;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public async Task<TripItMisfiledJobState?> GetAsync(string owner, CancellationToken ct)
    {
        TripItMisfiledJobState? found = null;
        var file = FileOf(owner);
        await Gate.WaitAsync(ct);
        try
        {
            if (File.Exists(file)) found = Read(_protector.CreateProtector(SignInPaths.CheckOwner(owner)), await File.ReadAllBytesAsync(file, ct));
        }
        finally
        {
            Gate.Release();
        }
        return found;
    }

    /// <summary>Replaces the person's state with what <paramref name="change"/> makes of it; null is turned off.</summary>
    public async Task UpdateAsync(string owner, Func<TripItMisfiledJobState?, TripItMisfiledJobState?> change, CancellationToken ct)
    {
        var file = FileOf(owner);
        var protector = _protector.CreateProtector(SignInPaths.CheckOwner(owner));
        await Gate.WaitAsync(ct);
        try
        {
            var exists = File.Exists(file);
            var before = exists ? Read(protector, await File.ReadAllBytesAsync(file, ct)) : null;
            var after = change(before);
            if (after is null)
            {
                // Also a file that cannot be read.
                if (exists) File.Delete(file);
                return;
            }
            if (ReferenceEquals(before, after)) return;
            // Written beside the file and moved over it, so a reader never sees half of it.
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(temp, protector.Protect(JsonSerializer.SerializeToUtf8Bytes(after)), ct);
            File.Move(temp, file, overwrite: true);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static TripItMisfiledJobState? Read(IDataProtector protector, byte[] bytes)
    {
        try
        {
            return JsonSerializer.Deserialize<TripItMisfiledJobState>(protector.Unprotect(bytes));
        }
        catch (Exception ex) when (ex is JsonException or CryptographicException)
        {
            return null;
        }
    }
}

/// <summary>
/// The hourly TripIt job (#396, #568), for each person who turned it on at <see cref="Path"/>: moves every misfiled plan, as
/// the tool <c>tripit_move_misfiled_plans</c> does, and tells the server owner's phone. It uses the TripIt session the person's
/// connector keeps (in their Bitwarden, when linked), so it has no sign-in of its own. A run missed while the server was off
/// runs when it is back.
/// </summary>
public sealed class TripItMisfiledJob(IServiceScopeFactory scopes, TripItMisfiledJobStore store, TimeProvider time, AuthIssuer address,
    PersonAdmission admission, ILogger<TripItMisfiledJob> log) : BackgroundService
{
    public const string Path = "/account/tripit-job";

    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    private static readonly TimeSpan LookEvery = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (true)
        {
            await Task.Delay(LookEvery, time, stoppingToken);
            try
            {
                await RunDueAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                // A fault must not end the job for good; the next look tries again.
                log.LogError(ex, "The hourly TripIt job could not run.");
            }
        }
    }

    /// <summary>Runs the job for each person whose last run is an hour old.</summary>
    public async Task RunDueAsync(CancellationToken ct)
    {
        foreach (var owner in store.Owners())
        {
            try
            {
                if (await store.GetAsync(owner, ct) is { } state && (state.LastRun is not { } last || time.GetUtcNow() - last >= Interval)
                    // Taken off the allowlist: the person's connectors stop, and so does their job.
                    && await admission.IsAllowedAsync(owner, ct))
                    await RunAsync(owner, state, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // One person's fault must not stop the others' jobs.
                log.LogError(ex, "A person's hourly TripIt job could not run.");
            }
        }
    }

    private async Task RunAsync(string owner, TripItMisfiledJobState state, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        // Without a way to tell the owner nothing runs: a move nobody hears of is worse than none. Nor without the TripIt service.
        if (scope.ServiceProvider.GetService<OwnerNotice>() is not { IsSetUp: true } phone
            || scope.ServiceProvider.GetService<TripItToolContext>() is not { } tripIt) return;

        // First, so a server that stops during a run does not repeat it at once, and a failing run waits its hour too.
        var started = time.GetUtcNow();
        await SaveAsync(owner, state.Account, s => s with { LastRun = started }, ct);

        IReadOnlyList<string> messages;
        TripItMisfiledJobState next;
        try
        {
            tripIt.ActFor(owner, state.Account);
            MisfiledPlanResult? result = null;
            await tripIt.RunAsync("tripit_move_misfiled_plans", async operations =>
            {
                var report = await operations.FindMisfiledPlansAsync(ct);
                result = await operations.MoveMisfiledPlansAsync(report, report.Misfiled, ct);
                return "";
            }, ct);
            (messages, next) = TripItMisfiledNotices.Of(result!, state);
            log.LogInformation("The hourly TripIt job moved {Moved} plans and skipped {Skipped}.", result!.Moved.Count, result.Skipped.Count);
        }
        catch (McpException ex)
        {
            // Written for the person; the tool has logged the rest.
            (messages, next) = TripItMisfiledNotices.OfFailure(ex.Message, state);
            log.LogWarning("The hourly TripIt job failed.");
        }

        // Kept before they are sent: the plans have moved, so a server that stops here still tells the owner.
        IReadOnlyList<string> unsent = [.. state.Unsent ?? [], .. messages];
        await SaveAsync(owner, state.Account, _ => next with { LastRun = started, Unsent = unsent }, CancellationToken.None);
        foreach (var message in unsent)
        {
            // One the phone does not take does not hold up the next.
            if (!await phone.SendAsync("Multiplex", message, new Uri(address.Issuer + Path), ct)) continue;
            unsent = [.. unsent.Where(m => !ReferenceEquals(m, message))];
            await SaveAsync(owner, state.Account, s => s with { Unsent = unsent }, CancellationToken.None);
        }
    }

    /// <summary>Saves what a run changed, unless the person turned the job off or chose another account meanwhile.</summary>
    private Task SaveAsync(string owner, string account, Func<TripItMisfiledJobState, TripItMisfiledJobState> change, CancellationToken ct) =>
        store.UpdateAsync(owner, s => s is not null && s.Account == account ? change(s) : s, ct);
}

/// <summary>What the TripIt job tells the owner: every move, a skipped plan once for each reason, and a failure once while it repeats.</summary>
public static partial class TripItMisfiledNotices
{
    public static (IReadOnlyList<string> Messages, TripItMisfiledJobState Next) Of(MisfiledPlanResult result, TripItMisfiledJobState state)
    {
        var messages = result.Moved.Select(m => $"TripIt: moved {Label(m.Plan.Plan, m.Plan.People)} to '{m.To.Name}'").ToList();
        var skipped = result.Skipped.Select(s => (Plan: s, Key: $"{s.PlanUuid}|{s.Reason}")).ToList();
        messages.AddRange(skipped.Where(s => state.Skipped?.Contains(s.Key) != true)
            // Trip ids in a reason mean nothing on a phone.
            .Select(s => $"TripIt: left {Label(s.Plan.Plan, s.Plan.People)} in '{s.Plan.From.Name}': {TripId().Replace(s.Plan.Reason, "")}"));
        return (messages, state with
        {
            Skipped = [.. skipped.Select(s => s.Key)],
            Error = null,
            LastResult = $"Moved {result.Moved.Count}, left {result.Skipped.Count} in place.",
        });
    }

    public static (IReadOnlyList<string> Messages, TripItMisfiledJobState Next) OfFailure(string error, TripItMisfiledJobState state) =>
        (state.Error == error ? [] : [$"TripIt job failed: {error}"], state with { Error = error, LastResult = $"Failed: {error}" });

    /// <summary>"NZ 5061 AKL → ZQN 2026-12-08 (ABC123)" for Abigail becomes "NZ 5061 AKL → ZQN Dec 8 (Abigail)".</summary>
    internal static string Label(string plan, IReadOnlyList<string> people)
    {
        var label = IsoDate().Replace(ConfirmationCode().Replace(plan, ""), m =>
            DateOnly.TryParseExact(m.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? date.ToString("MMM d", CultureInfo.InvariantCulture) : m.Value);
        return people.Count > 0 ? $"{label} ({string.Join(", ", people)})" : label;
    }

    [GeneratedRegex(@"\s*\([^()]*\)\s*$")]
    private static partial Regex ConfirmationCode();

    [GeneratedRegex(@"\b\d{4}-\d{2}-\d{2}\b")]
    private static partial Regex IsoDate();

    [GeneratedRegex(@"\s*\([0-9a-fA-F]{8}(?:-?[0-9a-fA-F]{4}){3}-?[0-9a-fA-F]{12}\)")]
    private static partial Regex TripId();
}

public static class TripItMisfiledJobRegistration
{
    public static IServiceCollection AddTripItMisfiledJob(this IServiceCollection services)
    {
        services.TryAddSingleton<TripItMisfiledJobStore>();
        services.AddSingleton<TripItMisfiledJob>();
        services.AddHostedService(sp => sp.GetRequiredService<TripItMisfiledJob>());
        return services;
    }
}
