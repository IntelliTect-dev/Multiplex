using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using TripIt.Json;
using TripIt.Models;

namespace TripIt.Tools;

/// <summary>A trip as a misfiled-plan report names it.</summary>
/// <param name="Uuid">Null for a trip that does not exist yet: moving creates it.</param>
public sealed record MisfiledTripRef(string? Uuid, string Name);

/// <summary>
/// A plan TripIt filed into one of my trips although I am not among its travelers, and the
/// not-travelling trip it belongs in.
/// </summary>
/// <param name="Plan">A short label: "DL 3794 MSN → GEG 2026-12-19 (GEOH5X)".</param>
/// <param name="People">The plan's travelers, as named in trip names ("Abigail", "Lindsay Anderson").</param>
/// <param name="StartDate">The plan's first day, <c>yyyy-MM-dd</c>.</param>
/// <param name="EndDate">The plan's last day, <c>yyyy-MM-dd</c>.</param>
/// <param name="Destination">The booking's destination, "Spokane, WA".</param>
/// <param name="To">The trip it moves to: an existing one, or (Uuid null) one moving creates.</param>
public sealed record MisfiledPlan(
    TripItObjectType Type,
    string PlanUuid,
    string Plan,
    MisfiledTripRef From,
    IReadOnlyList<string> People,
    string StartDate,
    string EndDate,
    string Destination,
    MisfiledTripRef To);

/// <summary>A plan that looks misfiled but was left where it is, and why.</summary>
public sealed record SkippedMisfiledPlan(
    TripItObjectType Type,
    string PlanUuid,
    string Plan,
    MisfiledTripRef From,
    IReadOnlyList<string> People,
    string Reason);

/// <summary>What <see cref="TripItOperations.FindMisfiledPlansAsync"/> found. Changes nothing.</summary>
public sealed record MisfiledPlanReport(IReadOnlyList<MisfiledPlan> Misfiled, IReadOnlyList<SkippedMisfiledPlan> Skipped);

/// <summary>A misfiled plan that was moved, and the trip it went to.</summary>
public sealed record MovedMisfiledPlan(MisfiledPlan Plan, MisfiledTripRef To, bool CreatedTrip);

/// <summary>
/// The outcome of moving misfiled plans: what moved, what was found but not moved (a dry run, or
/// declined), and what was skipped (when found, or because its move failed) with the reason.
/// </summary>
public sealed record MisfiledPlanResult(
    IReadOnlyList<MovedMisfiledPlan> Moved,
    IReadOnlyList<MisfiledPlan> NotMoved,
    IReadOnlyList<SkippedMisfiledPlan> Skipped);

/// <summary>
/// Misfiled plans: reservations TripIt auto-filed into an upcoming trip I travel on although its
/// traveler list does not include me (bookings for family members that I forwarded). Each moves to
/// a trip I own or edit but do not travel on, named "&lt;YYYY&gt;-&lt;MM&gt;: &lt;names&gt; &lt;destination&gt;".
/// </summary>
public sealed partial class TripItOperations
{
    /// <summary>Legs further apart than this are separate journeys (out and back), not a connection.</summary>
    private static readonly TimeSpan s_stopover = TimeSpan.FromHours(24);

    /// <summary>
    /// Finds misfiled plans in upcoming trips I travel on, and where each belongs: an upcoming trip
    /// I do not travel on for the same people whose dates overlap (or that already has the name the
    /// plan's trip would get), else a new trip. Anything it cannot tell for sure is skipped, with
    /// the reason. Changes nothing.
    /// </summary>
    public async Task<MisfiledPlanReport> FindMisfiledPlansAsync(CancellationToken ct)
    {
        var profile = await client.GetProfileAsync(ct).ConfigureAwait(false);
        var me = await client.GetMyProfileRefAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(profile.FirstName) || string.IsNullOrWhiteSpace(profile.LastName) || me is null)
        {
            throw new InvalidOperationException(
                "The TripIt profile has no first and last name, so its plans cannot be matched to you. Nothing was checked.");
        }
        var self = new Person(profile.FirstName.Trim(), profile.LastName.Trim());

        var trips = await client.Trips.ListWithObjectsAsync(TripTimeframe.Upcoming, 100, 1, ct, TripTravelerFilter.All)
            .ConfigureAwait(false);
        var targets = new List<TargetTrip>();
        var sources = new List<TripDetail>();
        foreach (var trip in trips)
        {
            var mine = TripsClient.Participants(trip, me).FirstOrDefault(p => p.IsMe);
            if (mine is null) continue;
            if (mine.IsTraveler) sources.Add(trip);
            else if (!mine.IsReadOnly && trip.Trip.Uuid is { } uuid)
            {
                targets.Add(new TargetTrip(uuid, trip.Trip.DisplayName ?? "", trip.Trip.StartDate, trip.Trip.EndDate,
                    PeopleOn(trip)));
            }
        }

        var misfiled = new List<MisfiledPlan>();
        var skipped = new List<SkippedMisfiledPlan>();
        var destinations = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        // Earliest first, so a trip shared by several bookings is named after the first of them.
        var candidates = sources
            .SelectMany(trip => trip.Objects.SelectMany(kv => kv.Value.Select(plan => (Trip: trip, Type: kv.Key, Plan: plan))))
            .OrderBy(c => StartOf(c.Type, c.Plan), StringComparer.Ordinal);
        foreach (var (trip, type, plan) in candidates)
        {
            var from = new MisfiledTripRef(trip.Trip.Uuid, trip.Trip.DisplayName ?? "");
            var (travelers, unnamed) = Travelers(type, plan);
            // Airlines often run my first and middle names together ("MARKSTUART"): on a flight, a
            // first name that starts with mine under my last name is me, not a maybe.
            if (travelers.Count == 0
                || travelers.Any(t => t.SameAs(self) || (type == TripItObjectType.Air && t.StartsAs(self)))) continue;

            var uuid = TripItJson.Str(plan, "uuid") ?? "";
            var journey = type == TripItObjectType.Air ? OutboundJourney(plan) : null;
            var label = PlanLabel(type, plan, journey?.Arrival?.Code);
            var people = travelers.Select(t => t.NameIn(self)).ToList();
            SkippedMisfiledPlan Skip(string reason) => new(type, uuid, label, from, people, reason);

            if (unnamed)
            {
                skipped.Add(Skip("A traveler on this plan has no first and last name, so it cannot be told whether you are on it."));
                continue;
            }
            if (travelers.FirstOrDefault(t => t.MayBe(self)) is { } maybe)
            {
                skipped.Add(Skip(
                    $"The traveler '{maybe.First} {maybe.Last}' may be you (your profile says {self.First} {self.Last}), so it was left where it is."));
                continue;
            }

            if (type != TripItObjectType.Air)
            {
                skipped.Add(Skip($"Only flights are moved automatically; this {type.ToDisplayName()} plan was left where it is."));
                continue;
            }
            if (journey!.Error is { } error)
            {
                skipped.Add(Skip(error));
                continue;
            }
            string? destination;
            try
            {
                destination = await DestinationAsync(journey.Arrival!, destinations, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not TripItAuthenticationException)
            {
                skipped.Add(Skip($"Looking up the destination airport {journey.Arrival!.Code} failed: {TripItErrorText.Describe(ex)}"));
                continue;
            }
            if (destination is null)
            {
                skipped.Add(Skip(
                    $"TripIt could not place the destination airport {journey.Arrival!.Code} in a city, so the trip could not be named."));
                continue;
            }

            var name = MisfiledTripName(journey.StartDate!, people, destination);
            var named = targets.Where(t => t.NameIs(name)).ToList();
            var fits = named.Count > 0
                ? named
                : targets.Where(t => t.Overlaps(travelers, journey.StartDate!, journey.EndDate!)).ToList();
            if (fits.Count > 1)
            {
                skipped.Add(Skip("More than one trip could take it: " +
                    string.Join(", ", fits.Select(t => $"'{t.Name}'" + (t.Uuid is null ? "" : $" ({t.Uuid})"))) + "."));
                continue;
            }
            var target = fits.SingleOrDefault();
            if (target is null && sources.FirstOrDefault(t => string.Equals(t.Trip.DisplayName, name, StringComparison.OrdinalIgnoreCase))
                    is { } clash)
            {
                skipped.Add(Skip(
                    $"A trip named '{name}' ({clash.Trip.Uuid}) already exists but marks you as travelling, so a second one was " +
                    "not created. Mark yourself as not travelling on it (or rename it), then run again."));
                continue;
            }
            if (target is null)
            {
                target = new TargetTrip(null, name, journey.StartDate, journey.EndDate, [.. travelers]);
                targets.Add(target);
            }
            else if (target.Uuid is null)
            {
                target.Extend(journey.StartDate!, journey.EndDate!);
            }
            misfiled.Add(new MisfiledPlan(type, uuid, label, from, people, journey.StartDate!, journey.EndDate!,
                destination, new MisfiledTripRef(target.Uuid, target.Name)));
        }

        return new MisfiledPlanReport(misfiled, skipped);
    }

    /// <summary>
    /// Moves the <paramref name="approved"/> plans of a <paramref name="report"/>, creating each
    /// new trip once (not travelling, shared with the Inner Circle, spanning the plans moved into
    /// it). A plan whose move fails is reported as skipped and the rest still move.
    /// </summary>
    public async Task<MisfiledPlanResult> MoveMisfiledPlansAsync(MisfiledPlanReport report, IReadOnlyCollection<MisfiledPlan> approved,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(approved);
        var moved = new List<MovedMisfiledPlan>();
        var skipped = new List<SkippedMisfiledPlan>(report.Skipped);
        var created = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var unusable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var reportedCreated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var plan in report.Misfiled.Where(approved.Contains))
        {
            ct.ThrowIfCancellationRequested();
            SkippedMisfiledPlan Skip(string reason) => new(plan.Type, plan.PlanUuid, plan.Plan, plan.From, plan.People, reason);
            if (plan.To.Uuid is null && unusable.TryGetValue(plan.To.Name, out var why))
            {
                skipped.Add(Skip(why));
                continue;
            }
            try
            {
                var to = plan.To.Uuid;
                if (to is null && !created.TryGetValue(plan.To.Name, out to))
                {
                    to = await CreateMisfiledTripAsync(plan, approved, ct).ConfigureAwait(false);
                    if (to is null)
                    {
                        throw new InvalidOperationException("TripIt created the trip but returned no uuid.");
                    }
                    created[plan.To.Name] = to;
                }
                await MovePlanAsync(plan.Type, plan.PlanUuid, to, ct).ConfigureAwait(false);
                var createdTrip = plan.To.Uuid is null && reportedCreated.Add(plan.To.Name);
                moved.Add(new MovedMisfiledPlan(plan, new MisfiledTripRef(to, plan.To.Name), createdTrip));
            }
            catch (TripItPartialWriteException ex)
            {
                // The trip exists but still marks me as travelling, and repairing it failed: moving into it would
                // file the plan in another trip of mine, and creating it again would make a duplicate.
                unusable[plan.To.Name] = $"The trip '{plan.To.Name}' was created ({ex.CreatedUuid}) but could not be marked as " +
                    $"one you do not travel on ({TripItErrorText.Describe(ex.InnerException ?? ex)}). Mark yourself as not " +
                    "travelling on it, then run again.";
                skipped.Add(Skip(unusable[plan.To.Name]));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                skipped.Add(Skip("The move failed: " + TripItErrorText.Describe(ex)));
            }
        }
        return new MisfiledPlanResult(moved, [.. report.Misfiled.Where(p => !approved.Contains(p))], skipped);
    }

    /// <summary>
    /// Creates the not-travelling trip <paramref name="plan"/> moves to, spanning every approved plan
    /// bound for it. If TripIt created it but did not take "not travelling", that step is tried once
    /// more; if it fails again, <see cref="TripItPartialWriteException"/> names the trip.
    /// </summary>
    private async Task<string?> CreateMisfiledTripAsync(MisfiledPlan plan, IReadOnlyCollection<MisfiledPlan> approved, CancellationToken ct)
    {
        var sharing = approved.Where(p => p.To.Uuid is null && string.Equals(p.To.Name, plan.To.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        try
        {
            var trip = await CreateTripAsync(new NewTrip(
                Destination: plan.Destination,
                StartDate: sharing.Select(p => p.StartDate).Min(StringComparer.Ordinal)!,
                EndDate: sharing.Select(p => p.EndDate).Max(StringComparer.Ordinal)!,
                Name: plan.To.Name,
                ShareWithInnerCircle: true,
                IAmTraveling: false), ct).ConfigureAwait(false);
            return trip.Uuid;
        }
        catch (TripItPartialWriteException partial)
        {
            try
            {
                await UpdateTripAsync(partial.CreatedUuid, new TripChanges(IAmTraveling: false), ct).ConfigureAwait(false);
                return partial.CreatedUuid;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new TripItPartialWriteException(partial.CreatedUuid, partial.Message, ex);
            }
        }
    }

    /// <summary>The MCP form of <see cref="FindMisfiledPlansAsync"/>: what would move where, and what is skipped. Changes nothing.</summary>
    [Description(TripItDocs.FindMisfiledPlans)]
    public async Task<string> ListMisfiledPlansAsync(CancellationToken ct)
    {
        var report = await FindMisfiledPlansAsync(ct).ConfigureAwait(false);
        return ToJson(new
        {
            misfiled = report.Misfiled.Select(p => Shape(p, p.To, p.To.Uuid is null)),
            skipped = report.Skipped.Select(Shape),
        });
    }

    /// <summary>The MCP form of <see cref="MoveMisfiledPlansAsync(MisfiledPlanReport, IReadOnlyCollection{MisfiledPlan}, CancellationToken)"/>: finds and moves every misfiled plan.</summary>
    [Description(TripItDocs.MoveMisfiledPlans)]
    public async Task<string> MoveMisfiledPlansAsync(CancellationToken ct)
    {
        var report = await FindMisfiledPlansAsync(ct).ConfigureAwait(false);
        var result = await MoveMisfiledPlansAsync(report, report.Misfiled, ct).ConfigureAwait(false);
        return ToJson(new
        {
            moved = result.Moved.Select(m => Shape(m.Plan, m.To, m.CreatedTrip)),
            skipped = result.Skipped.Select(Shape),
        });
    }

    private static object Shape(MisfiledPlan p, MisfiledTripRef to, bool newTrip) => new
    {
        type = p.Type.ToPathSegment(),
        plan_uuid = p.PlanUuid,
        plan = p.Plan,
        people = p.People,
        from_trip = new { uuid = p.From.Uuid, name = p.From.Name },
        to_trip = new { uuid = to.Uuid, name = to.Name, @new = newTrip },
    };

    private static object Shape(SkippedMisfiledPlan p) => new
    {
        type = p.Type.ToPathSegment(),
        plan_uuid = p.PlanUuid,
        plan = p.Plan,
        people = p.People,
        from_trip = new { uuid = p.From.Uuid, name = p.From.Name },
        reason = p.Reason,
    };

    /// <summary>"2026-12: Abigail &amp; Hanna Spokane, WA": the start month, the people, the destination.</summary>
    public static string MisfiledTripName(string startDate, IReadOnlyList<string> people, string destination)
    {
        if (!DateOnly.TryParseExact(startDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
        {
            throw new ArgumentException($"'{startDate}' is not a yyyy-MM-dd date.", nameof(startDate));
        }
        var names = people.Count <= 1
            ? string.Concat(people)
            : string.Join(", ", people.Take(people.Count - 1)) + " & " + people[^1];
        return $"{start:yyyy-MM}: {names} {destination}";
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>A traveler named on a plan. Names are compared without regard to case: bookings use capitals.</summary>
    private sealed record Person(string First, string Last)
    {
        /// <summary>Is this me? Same last name and same first word of the first name: "MARK J" is still Mark.</summary>
        public bool SameAs(Person other)
            => string.Equals(FirstWord(First), FirstWord(other.First), StringComparison.OrdinalIgnoreCase)
               && string.Equals(Last, other.Last, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// My last name, and a first name that starts with mine: "MARKSTUART", "MARK STUART" or
        /// "MARK S" for Mark. A relative named "MARKUS" matches too; the names cannot tell them apart.
        /// Spaces are ignored, so "MARKSTUART" is also Mark Stuart.
        /// </summary>
        public bool StartsAs(Person self)
            => string.Equals(Last, self.Last, StringComparison.OrdinalIgnoreCase)
               && First.Replace(" ", "", StringComparison.Ordinal)
                   .StartsWith(self.First.Replace(" ", "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);

        /// <summary>The same traveler on two plans: the whole first name and the last name match.</summary>
        public bool IsSamePerson(Person other)
            => string.Equals(First, other.First, StringComparison.OrdinalIgnoreCase)
               && string.Equals(Last, other.Last, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Not clearly me, nor clearly someone else: my last name, and one first name starts the
        /// other ("MA" for Mark; "MARKJ" too, but on a flight <see cref="StartsAs"/> already counts
        /// that as me). Moving my own booking is the costly mistake, so these are left alone.
        /// </summary>
        public bool MayBe(Person self)
        {
            if (!string.Equals(Last, self.Last, StringComparison.OrdinalIgnoreCase)) return false;
            var mine = FirstWord(self.First);
            var theirs = FirstWord(First);
            return theirs.StartsWith(mine, StringComparison.OrdinalIgnoreCase) || mine.StartsWith(theirs, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>People who share my last name go by first name; anyone else by full name.</summary>
        public string NameIn(Person self)
            => string.Equals(Last, self.Last, StringComparison.OrdinalIgnoreCase)
                ? Title(First)
                : $"{Title(First)} {Title(Last)}";

        private static string FirstWord(string name) => name.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)[0];

        /// <summary>Bookings often write names in capitals; those are title-cased, any other casing is kept ("McDonald").</summary>
        private static string Title(string name)
            => name.Any(char.IsLower) ? name : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name.ToLowerInvariant());
    }

    /// <summary>A trip a misfiled plan can move to: one I do not travel on, or one the move will create.</summary>
    private sealed class TargetTrip(string? uuid, string name, string? start, string? end, List<Person> people)
    {
        public string? Uuid { get; } = uuid;
        public string Name { get; } = name;

        public bool NameIs(string planTripName) => string.Equals(Name, planTripName, StringComparison.OrdinalIgnoreCase);

        /// <summary>The same people, with overlapping dates. A trip with no plans has no people, so only its name can match.</summary>
        public bool Overlaps(IReadOnlyList<Person> travelers, string planStart, string planEnd)
            => people.Count > 0 && SamePeople(people, travelers)
               && start is not null && end is not null
               && string.CompareOrdinal(start, planEnd) <= 0 && string.CompareOrdinal(planStart, end) <= 0;

        public void Extend(string planStart, string planEnd)
        {
            if (start is null || string.CompareOrdinal(planStart, start) < 0) start = planStart;
            if (end is null || string.CompareOrdinal(planEnd, end) > 0) end = planEnd;
        }

        private static bool SamePeople(IReadOnlyList<Person> a, IReadOnlyList<Person> b)
            => a.All(x => b.Any(x.IsSamePerson)) && b.All(y => a.Any(y.IsSamePerson));
    }

    /// <summary>Everyone named on a trip's plans.</summary>
    private static List<Person> PeopleOn(TripDetail trip)
    {
        var people = new List<Person>();
        foreach (var (type, plans) in trip.Objects)
        {
            foreach (var p in plans.SelectMany(plan => Travelers(type, plan).People))
            {
                if (!people.Any(p.IsSamePerson)) people.Add(p);
            }
        }
        return people;
    }

    /// <summary>
    /// The distinct travelers a plan names under its type's key (Traveler, Guest, Driver, …), and
    /// whether any entry lacks a first or last name.
    /// </summary>
    private static (List<Person> People, bool Unnamed) Travelers(TripItObjectType type, JsonElement plan)
    {
        var people = new List<Person>();
        var unnamed = false;
        if (!PlanSchema.Types.TryGetValue(type, out var schema) || schema.TravelerKey is not { } key) return (people, unnamed);
        foreach (var t in TripItJson.AsList(plan, key))
        {
            var first = TripItJson.Str(t, "first_name")?.Trim();
            var last = TripItJson.Str(t, "last_name")?.Trim();
            if (string.IsNullOrEmpty(first) || string.IsNullOrEmpty(last))
            {
                unnamed = true;
                continue;
            }
            var person = new Person(first, last);
            if (!people.Any(person.IsSamePerson)) people.Add(person);
        }
        return (people, unnamed);
    }

    /// <summary>The plan's first day, for ordering: a flight's earliest leg, else its start.</summary>
    private static string StartOf(TripItObjectType type, JsonElement plan)
    {
        static string? DateOf(JsonElement e) => TripItJson.Obj(e, "StartDateTime") is { } d ? TripItJson.Str(d, "date") : null;
        return (type == TripItObjectType.Air
            ? TripItJson.AsList(plan, "Segment").Select(DateOf).OfType<string>().Min(StringComparer.Ordinal)
            : DateOf(plan)) ?? "";
    }

    /// <summary>An airport a journey ends at.</summary>
    private sealed record Arrival(string Code, string? City, string? AirportName);

    /// <summary>A flight's first journey (to its destination) and its whole date span, or why it has none.</summary>
    private sealed record Journey(Arrival? Arrival, string? StartDate, string? EndDate, string? Error);

    private sealed record Leg(DateTimeOffset Start, DateTimeOffset End, string StartDate, string EndDate,
        string? From, string? To, string? ToCity, string? ToAirportName);

    /// <summary>
    /// The legs up to the first stopover of a day or more: a round trip's destination is where the
    /// outbound legs end, not where the return lands.
    /// </summary>
    private static Journey OutboundJourney(JsonElement plan)
    {
        var legs = new List<Leg>();
        foreach (var seg in TripItJson.AsList(plan, "Segment"))
        {
            if (Moment(seg, "StartDateTime") is not { } start || Moment(seg, "EndDateTime") is not { } end)
            {
                return new Journey(null, null, null, "A leg of this flight has no complete departure or arrival time.");
            }
            legs.Add(new Leg(start.At, end.At, start.Date, end.Date, TripItJson.Str(seg, "start_airport_code"),
                TripItJson.Str(seg, "end_airport_code"), TripItJson.Str(seg, "end_city_name"),
                TripItJson.Str(seg, "end_airport_name")));
        }
        if (legs.Count == 0) return new Journey(null, null, null, "This flight has no legs.");
        legs.Sort((a, b) => a.Start.CompareTo(b.Start));

        var last = 0;
        while (last + 1 < legs.Count && legs[last + 1].Start - legs[last].End < s_stopover) last++;
        var arrival = legs[last];
        if (string.IsNullOrWhiteSpace(arrival.To))
        {
            return new Journey(null, null, null, "The flight's destination airport is not recorded.");
        }
        if (string.Equals(arrival.To, legs[0].From, StringComparison.OrdinalIgnoreCase))
        {
            return new Journey(null, null, null, $"The flight returns to {arrival.To} without a stopover, so it has no destination.");
        }
        return new Journey(new Arrival(arrival.To.Trim().ToUpperInvariant(), arrival.ToCity, arrival.ToAirportName),
            legs[0].StartDate, legs.Select(l => l.EndDate).Max(StringComparer.Ordinal), null);
    }

    /// <summary>A leg time with its date, or null when TripIt has no date, time or UTC offset for it.</summary>
    private static (DateTimeOffset At, string Date)? Moment(JsonElement seg, string key)
    {
        if (TripItJson.Obj(seg, key) is not { } dt) return null;
        var date = TripItJson.Str(dt, "date");
        var time = TripItJson.Str(dt, "time");
        var offset = TripItJson.Str(dt, "utc_offset");
        if (date is null || time is null || offset is null) return null;
        return DateTimeOffset.TryParseExact($"{date}T{time}{offset}", ["yyyy-MM-ddTHH:mm:sszzz", "yyyy-MM-ddTHH:mmzzz"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            ? (at, date)
            : null;
    }

    /// <summary>
    /// "Spokane, WA" for GEG. A flight names only the arrival city ("Spokane"), so the airport is
    /// looked up in TripIt's address search, and the city is read with the part after it (the
    /// state, or the country outside states) from the result that names the airport's code.
    /// </summary>
    private async Task<string?> DestinationAsync(Arrival arrival, Dictionary<string, string?> cache, CancellationToken ct)
    {
        if (cache.TryGetValue(arrival.Code, out var known)) return known;
        string? found = null;
        if (!string.IsNullOrWhiteSpace(arrival.City))
        {
            var query = arrival.AirportName ?? $"{arrival.Code} airport";
            var results = await client.Lookup.AddressesAsync(query, ct).ConfigureAwait(false);
            foreach (var r in results.Where(r => r.Label.Contains($"({arrival.Code})", StringComparison.OrdinalIgnoreCase)))
            {
                var parts = r.Label.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                var at = Array.FindLastIndex(parts, p => string.Equals(p, arrival.City.Trim(), StringComparison.OrdinalIgnoreCase));
                if (at >= 1 && at + 1 < parts.Length)
                {
                    found = $"{parts[at]}, {parts[at + 1]}";
                    break;
                }
            }
        }
        cache[arrival.Code] = found;
        return found;
    }

    /// <summary>
    /// "DL 3794 MSN → GEG 2026-12-19 (GEOH5X)" for a flight: its first flight number, where it starts,
    /// <paramref name="destination"/> (else the first leg's arrival), the date and the confirmation.
    /// The name, date and confirmation otherwise.
    /// </summary>
    private static string PlanLabel(TripItObjectType type, JsonElement plan, string? destination)
    {
        var conf = TripItJson.Str(plan, "supplier_conf_num") ?? TripItJson.Str(plan, "booking_site_conf_num");
        var suffix = conf is null ? "" : $" ({conf})";
        if (type == TripItObjectType.Air)
        {
            var legs = TripItJson.AsList(plan, "Segment")
                .OrderBy(s => TripItJson.Obj(s, "StartDateTime") is { } d ? $"{TripItJson.Str(d, "date")}T{TripItJson.Str(d, "time")}" : "",
                    StringComparer.Ordinal)
                .ToList();
            if (legs.Count > 0)
            {
                var first = legs[0];
                var flight = string.Concat(TripItJson.Str(first, "marketing_airline_code"), " ",
                    TripItJson.Str(first, "marketing_flight_number")).Trim();
                var date = TripItJson.Obj(first, "StartDateTime") is { } sd ? TripItJson.Str(sd, "date") : null;
                var route = $"{TripItJson.Str(first, "start_airport_code")} → {destination ?? TripItJson.Str(first, "end_airport_code")}";
                return string.Join(" ", new[] { flight, route, date }.Where(s => !string.IsNullOrWhiteSpace(s))) + suffix;
            }
        }
        var name = TripItJson.Str(plan, "supplier_name") ?? TripItJson.Str(plan, "display_name") ?? type.ToDisplayName();
        var start = TripItJson.Obj(plan, "StartDateTime") is { } s ? TripItJson.Str(s, "date") : null;
        return (start is null ? name : $"{name} {start}") + suffix;
    }
}
