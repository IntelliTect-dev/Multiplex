namespace TripIt;

/// <summary>
/// Every description TripIt's front ends show: the MCP tools of both hosts (Multiplex's <c>/tripit/mcp</c> and the
/// local stdio server), the PowerShell commands, and the <see cref="Tools.TripItOperations"/> methods behind the tools
/// (#310). A host defines no description text of its own. Where the hosts differ, the Multiplex host's text has the
/// plain name (its destructive tools take a confirm step) and the stdio server's ends in <c>Stdio</c> (it acts on the
/// first call); the PowerShell commands' own wording ends in <c>Command</c>.
/// </summary>
public static class TripItDocs
{
    private const string PlanTypes = "air, lodging, car, rail, transport, cruise, restaurant, activity, note, directions, parking or map";

    private const string ConfirmStep =
        " Two-step: the first call (no confirm_token) changes nothing and returns a preview plus a confirm_token; show " +
        "the preview to the person and, only if they agree, call again with the same arguments and the token.";

    private const string ConfirmFirst = " It acts on the first call: confirm with the person before calling.";

    private const string WhoseTrips =
        "By default only the signed-in person's own trips: those they travel on. Trips the account only plans, edits " +
        "or follows for someone else (such as a family member's) are left out unless traveler='all' (every trip) or " +
        "'others' (only those) is passed.";

    private const string WhoseTripsCommand =
        "By default only the signed-in person's own trips: those they travel on. -Traveler All adds trips the account " +
        "only plans, edits or follows for someone else (such as a family member's); -Traveler Others lists only those.";

    // Which connector answers a flight question is the owner's decision (#492); GoogleFlightsDocs and DeltaDocs say the same.
    private const string ConfirmationNumberRouting =
        " When the person asks about a trip by its confirmation number, look for it in tripit_get_upcoming_itinerary " +
        "(upcoming trips) or the trip's tripit_get_trip and, for a Delta booking, also ask the Delta connector's delta_find_trip when it is connected. For a Delta itinerary Delta's details win; tell the " +
        "person about every difference between the two.";

    // ── Trips ────────────────────────────────────────────────────────────────

    public const string ListTrips =
        "Lists TripIt trips, upcoming (default) or past, one page at a time. " + WhoseTrips + " Returns each trip's " +
        "uuid, name, dates, primary location, web URL and my_role (traveler, editor or viewer; owner or not), plus " +
        "page_num, max_page and total_items; ask for the next pageNum while it is below max_page. An empty list means " +
        "no trips for that traveler choice in that timeframe. Read-only. Pass a uuid to " +
        "tripit_get_trip for the trip's flights, hotels and other plans; to find a trip by name or place, use " +
        "tripit_search_trips.";

    public const string SearchTrips =
        "Finds trips whose name, location, description or start date contains the text (case-insensitive), in upcoming " +
        "and, by default, past trips. Examples: 'Auckland', 'VSLive', '2025-06'. " + WhoseTrips + " Returns the query, a " +
        "count and the trip summaries (as tripit_list_trips gives them) with their uuids; count 0 means no trip " +
        "matched for that traveler choice: pass traveler='all' if the trip may be someone else's. It does not search " +
        "confirmation numbers: those are in tripit_get_upcoming_itinerary and tripit_get_trip. Read-only. Pass a " +
        "uuid to tripit_get_trip.";

    public const string GetTrip =
        "Gets one trip by uuid with everything in it: a chronological itinerary of flights (one line per leg, with seats " +
        "and flight status), lodging, car rentals, rail, ground transport, cruises, restaurants, activities, notes, " +
        "parking and directions, with confirmation numbers and local times with time zones, and who the trip is shared " +
        "with (participants, each with a profile_ref). Each itinerary line has an object_uuid (and a segment_uuid for a " +
        "leg) for tripit_get_object, tripit_update_plan, tripit_move_plan and the delete tools. Read-only. Get the uuid " +
        "from tripit_list_trips or tripit_search_trips; for every upcoming trip at once, use tripit_get_upcoming_itinerary." +
        ConfirmationNumberRouting;

    public const string GetUpcomingItinerary =
        "Returns every upcoming trip with its full chronological itinerary (flights with seats and status, hotels, cars " +
        "and other plans, confirmation numbers, local times with time zones) in one call. " + WhoseTrips + " Use " +
        "traveler='all' only when the person asks about someone else's travel too, such as a family member's flight. " +
        "A trip they travel on can still hold someone else's booking (see tripit_find_misfiled_plans). It covers the " +
        "first 100 upcoming trips. withinDays keeps only trips starting soon. Returns {trips: [...]}; an empty list " +
        "means no upcoming trip matches for that traveler choice. Read-only. For one trip use tripit_get_trip; for " +
        "the list without itineraries use tripit_list_trips. Use it first for the status of a flight on the person's own " +
        "trips." + ConfirmationNumberRouting;

    // ── Travel objects ───────────────────────────────────────────────────────

    public const string ListObjects =
        "Lists the travel objects (reservations and plans) in one trip, or in Unfiled Items (objects TripIt could not " +
        "assign to a trip), as itinerary lines, one page at a time. Give exactly one of tripUuid or unfiledOnly=true. " +
        "Returns page_num, page_size, max_page and total_items with the itinerary; ask for the next pageNum while it is " +
        "below max_page. The type filter applies to each page after TripIt returns it, so a page can come back short or " +
        "empty while later pages still match. Read-only. To file an unfiled item, pass its type and object_uuid to " +
        "tripit_move_plan.";

    public const string GetObject =
        "Gets one travel object (a flight reservation, hotel stay, car rental, ...) by type and object uuid, with every " +
        "field TripIt holds for it (empty fields removed) and its itinerary lines. Use the object_uuid from an itinerary " +
        "line, not the segment_uuid. Read-only. Its field names are the ones tripit_update_plan takes.";

    // ── Account ──────────────────────────────────────────────────────────────

    public const string GetProfile =
        "Gets the signed-in account's own TripIt profile: name, screen name, home city, company, email addresses and " +
        "similar account attributes. Read-only.";

    public const string GetTravelerProfile =
        "Gets the signed-in account's own traveler profile: loyalty and frequent-traveler programs, known traveler and " +
        "redress numbers, passport and license details, and seat and meal preferences as stored in TripIt. " +
        "Identity-document and membership numbers are masked to their last 4 characters unless revealNumbers=true; " +
        "reveal them only when the person asks for a number. Read-only.";

    public const string ListAlerts =
        "Lists the signed-in account's TripIt Pro alerts and account notices (flight changes, check-in reminders, " +
        "premium and account alerts), with the count of new alerts. No alert entries in the result means no alerts. Read-only.";

    public const string GetPurchasedProducts =
        "Gets the signed-in account's TripIt subscription status: Pro tier, entitlements and expiry. Read-only.";

    // ── Lookups and reference ────────────────────────────────────────────────

    public const string Lookup =
        "Looks up reference data with TripIt's own autocomplete: airports (id = IATA code), airlines (id = IATA code), " +
        "places and cities, countries (ISO code), states, or street addresses. Use it to resolve codes before " +
        "tripit_add_flight, tripit_lookup_flight or tripit_add_plan, or to read codes in an itinerary. An empty list " +
        "means nothing matched. Read-only.";

    public const string LookupFlight =
        "Looks up a scheduled flight by airline code, flight number and date: its origin and destination airports and " +
        "local departure and arrival times (found: true), or found: false with a message when TripIt has no schedule. " + "tripit_add_flight does this itself for a leg given without a route. " +
        "Read-only. It gives the schedule, not live status. For the status of a flight on the person's own trips, use " +
        "tripit_get_upcoming_itinerary; for any other Delta flight, ask Delta: send the person to delta.com, " +
        "because no connector reads Delta's flight status yet.";

    public const string DescribePlanFields =
        "Lists the fields TripIt accepts for a plan type, including the nested shapes for dates, addresses, agency and " +
        "travelers, for the fieldsJson of tripit_add_plan and the changesJson of tripit_update_plan. Needs no TripIt call.";

    public const string FindMisfiledPlans =
        "Finds misfiled plans: bookings TripIt filed into an upcoming trip the signed-in person travels on although they " +
        "are not among the plan's travelers (such as family members' flights they forwarded). For each it names the trip " +
        "it belongs in: an existing trip the person plans but does not travel on for the same people, or a new one named " +
        "'<YYYY>-<MM>: <names> <destination>'. Plans it cannot place for sure are listed as skipped, with the reason. On a " +
        "flight, a traveler with the person's last name whose first name starts with theirs ('MARKSTUART' for Mark) counts " +
        "as the person, so that flight is neither moved nor listed. An empty list means nothing is misfiled. Changes nothing; tripit_move_misfiled_plans moves them.";

    // ── Diagnostics ──────────────────────────────────────────────────────────

    public const string SessionStatus =
        "Reports whether Multiplex holds a TripIt session for the signed-in account, when it was captured, whether it can " +
        "be refreshed from the account's browser profile, and whether TripIt currently accepts it. Use it when TripIt " +
        "tools fail with a sign-in error. Never returns cookie values. Read-only.";

    public const string SessionStatusStdio =
        "Reports whether this server has a TripIt session, where it was loaded from, whether it can refresh it " +
        "automatically, and whether TripIt currently accepts it. Use it when TripIt tools fail with a sign-in error. " +
        "Never returns cookie values. Read-only.";

    // ── Trip writes ──────────────────────────────────────────────────────────

    public const string CreateTrip =
        "Creates a TripIt trip in the signed-in account and returns it with its uuid. Add plans to it afterwards with " +
        "tripit_add_flight, tripit_add_lodging, tripit_add_note or tripit_add_plan, passing that uuid. By default the " +
        "person travels on it and it is NOT shared with their Inner Circle. If the result says the trip was created but " +
        "a follow-up step failed, do not create it again: update the trip it names with tripit_update_trip.";

    public const string UpdateTrip =
        "Changes a trip's name, destination, dates, description, Inner Circle sharing, purpose, or whether the owner " +
        "travels on it. Works on trips the person does not travel on too. Only the parameters given change; everything " +
        "else is kept. Does not move or change the trip's plans (use tripit_update_plan or tripit_move_plan). Returns the " +
        "updated trip.";

    public const string DeleteTrip =
        "PERMANENTLY deletes a trip AND every plan in it (flights, hotels, notes ...). There is no undo. confirmName must " +
        "equal the trip's exact current name (get it from tripit_get_trip), as a guard against deleting the wrong trip. " +
        "To delete one plan instead, use tripit_delete_plan." + ConfirmStep;

    public const string DeleteTripStdio =
        "PERMANENTLY deletes a trip AND every plan in it (flights, hotels, notes ...). There is no undo. confirmName must " +
        "equal the trip's exact current name (get it from tripit_get_trip), as a guard against deleting the wrong trip. " +
        "To delete one plan instead, use tripit_delete_plan." + ConfirmFirst;

    public const string MergeTrips =
        "Merges one trip into another: every plan in the source trip moves into the destination, and the source trip is " +
        "DELETED. Use it when TripIt split one journey into duplicate trips. confirmSourceName must equal the source " +
        "trip's exact current name. To move a single plan instead, use tripit_move_plan." + ConfirmStep;

    public const string MergeTripsStdio =
        "Merges one trip into another: every plan in the source trip moves into the destination, and the source trip is " +
        "DELETED. Use it when TripIt split one journey into duplicate trips. confirmSourceName must equal the source " +
        "trip's exact current name. To move a single plan instead, use tripit_move_plan." + ConfirmFirst;

    // ── Participants ─────────────────────────────────────────────────────────

    public const string AddParticipants =
        "Shares a trip with people by email. TRIPIT EMAILS EACH ADDRESS AN INVITATION. Roles: 'viewer' (read-only, the " +
        "default), 'editor' (can edit, not travelling), 'traveler' (can edit and is travelling). The trip's participants " +
        "then show in tripit_get_trip." + ConfirmStep;

    public const string AddParticipantsStdio =
        "Shares a trip with people by email. TRIPIT EMAILS EACH ADDRESS AN INVITATION: confirm the addresses and role " +
        "with the person first. Roles: 'viewer' (read-only, the default), 'editor' (can edit, not travelling), " +
        "'traveler' (can edit and is travelling). The trip's participants then show in tripit_get_trip.";

    public const string ChangeParticipantRole =
        "Changes someone's role on a trip to 'viewer', 'editor' or 'traveler'. Take the profile_ref from the " +
        "participants tripit_get_trip lists. It acts on the first call (no confirm step): confirm with the person " + "first. Returns the trip's participants with their roles.";

    public const string RemoveParticipant =
        "Removes someone from a trip so they no longer see it. Take the profile_ref from the participants tripit_get_trip " +
        "lists. The owner cannot be removed." + ConfirmStep;

    public const string RemoveParticipantStdio =
        "Removes someone from a trip so they no longer see it. Take the profile_ref from the participants tripit_get_trip " +
        "lists. The owner cannot be removed." + ConfirmFirst;

    // ── Plans ────────────────────────────────────────────────────────────────

    public const string AddFlight =
        "Adds a flight reservation with one or more legs and returns it. For each leg give airline_code, flight_number " +
        "and date; the route and scheduled times are looked up (as tripit_lookup_flight does) when from, to and the " +
        "times are left out. TripIt then fills in airport names, time zones, aircraft and duration. Legs of one booking " +
        "(such as outbound and return on one confirmation) belong in one call. Without tripUuid TripIt files it in a " +
        "trip whose dates match, or leaves it in Unfiled Items. The result lists any assumption made (for example an unknown arrival date).";

    public const string AddLodging =
        "Adds a hotel or other stay and returns it. Without tripUuid TripIt files it in a trip whose dates match, or " +
        "leaves it in Unfiled Items. For other plan " +
        "types use tripit_add_plan.";

    public const string AddNote =
        "Adds a free-form note to a trip, optionally dated, timed and placed, and returns it.";

    public const string AddPlan =
        "Adds any kind of plan (car rental, train, ground transport, cruise, restaurant, activity, parking, map, " +
        "directions, or flight, lodging or note) from TripIt field names, and returns it. Call tripit_describe_plan_fields " +
        "first for the type's fields; for flights and hotels tripit_add_flight and tripit_add_lodging are simpler. " +
        "Without tripUuid TripIt files it in a trip whose dates match, or leaves it in Unfiled Items. Example car: {\"supplier_name\":\"Hertz\"," +
        "\"supplier_conf_num\":\"K123\",\"StartDateTime\":{\"date\":\"2027-01-18\",\"time\":\"09:00\"}," +
        "\"EndDateTime\":{\"date\":\"2027-01-21\",\"time\":\"12:00\"},\"start_location_name\":\"KEF Airport\"}.";

    public const string UpdatePlan =
        "Changes fields of an existing plan and returns it; everything not mentioned is kept. Nested objects merge " +
        "(e.g. {\"StartDateTime\":{\"time\":\"16:00\"}} changes only the time); a null removes a field. For flights, " +
        "trains, transfers and cruises, pass segmentUuid to change one leg (the fields are then segment fields such as " +
        "seats). A Segment array must name every existing leg by its uuid (each merges into that leg; legs without a uuid " +
        "are added): leaving a leg out is refused, because it would delete the leg. To remove a leg use " +
        "tripit_delete_segment; to move the plan to another trip use tripit_move_plan.";

    public const string DeletePlan =
        "PERMANENTLY deletes one plan: a whole flight reservation with all its legs, a hotel stay, a note ... To remove a " +
        "single leg instead, use tripit_delete_segment." + ConfirmStep;

    public const string DeletePlanStdio =
        "PERMANENTLY deletes one plan: a whole flight reservation with all its legs, a hotel stay, a note ... To remove a " +
        "single leg instead, use tripit_delete_segment." + ConfirmFirst;

    public const string DeleteSegment =
        "PERMANENTLY deletes one leg (segment) of a flight, train, transfer or cruise, keeping the rest of the " +
        "reservation. Give the segment_uuid, type and object_uuid from the leg's itinerary line: the preview names the " +
        "plan and the leg, and the leg is deleted only if it still belongs to that plan. To delete the whole " +
        "reservation, use tripit_delete_plan." + ConfirmStep;

    public const string DeleteSegmentStdio =
        "PERMANENTLY deletes one leg (segment) of a flight, train, transfer or cruise, keeping the rest of the " +
        "reservation. Use the segment_uuid from the leg's itinerary line. To delete the whole reservation, use " +
        "tripit_delete_plan." + ConfirmFirst;

    public const string MovePlan =
        "Moves a plan to another trip, or to Unfiled Items when tripUuid is left out, and returns it. Use it to file " +
        "items TripIt could not place (tripit_list_objects with unfiledOnly=true lists them). For bookings filed in the " +
        "wrong person's trip, tripit_find_misfiled_plans and tripit_move_misfiled_plans do this in bulk.";

    public const string MoveMisfiledPlans =
        "Moves every misfiled plan (see tripit_find_misfiled_plans) into the trip it belongs in, creating that trip if " +
        "needed: the person plans it but does not travel on it, and it is shared with their Inner Circle. Returns what " +
        "moved and what was skipped, with the reason. Run tripit_find_misfiled_plans first and show the person what " +
        "will move.";

    public const string RawGet =
        "Escape hatch: an authenticated GET against a TripIt web API path (it must start with '/api/v2/') returning the " +
        "raw JSON. Some TripIt GETs change data (such as v2/move), so treat it as a write. Use it only when no other " +
        "TripIt tool covers the data.";

    // ── Parameters ───────────────────────────────────────────────────────────

    public const string Timeframe = "'upcoming' (default) or 'past'.";
    public const string TripPageSize = "Trips per page. Default 25. TripIt accepts large values (e.g. 500).";
    public const string PageNum = "1-based page number. Default 1.";
    public const string Traveler =
        "Whose trips: 'mine' (default): only trips the signed-in person travels on; 'all': every trip the account can " +
        "see, including trips it only plans, edits or follows for someone else; 'others': only trips they plan, edit " +
        "or follow but don't travel on.";
    public const string SearchText = "Text to look for in a trip's name, location, description or start date.";
    public const string IncludePast = "Also search past trips. Default true.";
    public const string MaxResults = "Most trips to return, upcoming first; a count equal to it means more may match. Default 25.";
    public const string TripUuidFromList = "The trip uuid (from tripit_list_trips or tripit_search_trips).";
    public const string IncludeRaw = "Also include the complete TripIt objects (empty fields removed). Default false.";
    public const string IncludeWeather =
        "Include TripIt's typical weather for the destination: historical climate averages (average high, low and " +
        "precipitation for those dates), not a forecast. Default false.";
    public const string WithinDays = "Only trips starting within this many days from today, including trips already under way; 0 (default) means no limit.";
    public const string ListTripUuid = "The trip uuid whose objects to list. Leave out with unfiledOnly=true.";
    public const string UnfiledOnly = "List Unfiled Items instead of a trip's objects. Default false.";
    public const string TypeFilter = "Optional type filter, applied to each page: " + PlanTypes + ".";
    public const string ObjectPageSize = "Objects per page, at most 100. Default 50.";
    public const string PlanType = "The plan type: " + PlanTypes + ".";
    public const string ObjectUuid = "The plan's object uuid (object_uuid in an itinerary line).";
    public const string RevealNumbers = "Return full document and membership numbers instead of masked ones. Default false.";
    public const string LookupKind = "One of: airport, airline, place, country, state, address.";
    public const string LookupQuery = "Search text, e.g. 'SEA', 'Alaska', 'Paris'.";
    public const string AirlineCode = "IATA airline code, e.g. 'FI'.";
    public const string FlightNumber = "Flight number without the airline code, e.g. '680'.";
    public const string FlightDate = "Departure date, yyyy-MM-dd, local to the departure airport.";

    public const string Destination = "Destination, e.g. 'Reykjavik, Iceland'.";
    public const string StartDate = "First day, yyyy-MM-dd.";
    public const string EndDate = "Last day, yyyy-MM-dd.";
    public const string TripName = "Trip name. TripIt makes one from the destination and dates when left out.";
    public const string TripDescription = "Free-text description.";
    public const string ShareWithInnerCircle =
        "Share with the person's Inner Circle (family or colleagues who see all their trips). Default false.";
    public const string Purpose = "'leisure' (default) or 'business'.";
    public const string IAmTraveling =
        "Whether the person travels on this trip; false means they only plan it for others. Default true.";
    public const string TripUuid = "The trip uuid.";
    public const string NewName = "New name. Left out: unchanged.";
    public const string NewDestination = "New destination. Left out: unchanged.";
    public const string NewStartDate = "New first day, yyyy-MM-dd. Left out: unchanged.";
    public const string NewEndDate = "New last day, yyyy-MM-dd. Left out: unchanged.";
    public const string NewDescription = "New description; an empty string clears it. Left out: unchanged.";
    public const string NewShareWithInnerCircle = "Share with the Inner Circle (true) or keep private (false). Left out: unchanged.";
    public const string NewPurpose = "'leisure' or 'business'. Left out: unchanged.";
    public const string NewIAmTraveling =
        "Whether the trip owner travels on it (true) or only plans it (false). Left out: unchanged.";
    public const string ConfirmName = "The trip's exact current name, as tripit_get_trip shows it.";
    public const string SourceTripUuid = "The trip to merge FROM (it is deleted).";
    public const string DestinationTripUuid = "The trip to merge INTO (it is kept).";
    public const string ConfirmSourceName = "The source trip's exact current name.";
    public const string Emails = "Email addresses, comma-separated. Each gets an invitation email from TripIt.";
    public const string ParticipantRole = "viewer (default), editor or traveler.";
    public const string NewParticipantRole = "viewer, editor or traveler.";
    public const string InvitationMessage = "Optional personal message included in the invitation email.";
    public const string ProfileRef = "The participant's profile_ref, from tripit_get_trip's participants.";
    public const string ConfirmToken =
        "Leave empty on the first call: nothing changes and you get a preview plus a confirm_token. Show the preview to " +
        "the person; only if they agree, call again with the same arguments and that confirm_token (valid 5 minutes).";

    public const string LegsJson =
        "JSON array of legs. Each: {\"airline_code\":\"FI\",\"flight_number\":\"680\",\"date\":\"2027-01-18\"," +
        " optional \"from\":\"SEA\",\"to\":\"KEF\",\"depart_time\":\"14:35\",\"arrive_date\":\"2027-01-19\"," +
        "\"arrive_time\":\"06:15\",\"seats\":\"12A\",\"service_class\":\"Economy\"}. Dates are yyyy-MM-dd and times " +
        "HH:mm, local to the airport.";
    public const string FileInTrip = "The trip uuid to file it in. Left out, TripIt files it in a trip whose dates match, or leaves it in Unfiled Items.";
    public const string FlightConfirmation = "Airline confirmation number (record locator).";
    public const string BookingSite = "Where it was booked, e.g. 'Delta' or 'Expedia'.";
    public const string FlightCost = "Total cost as text, with its currency, e.g. '$412.30'.";
    public const string TravelersJson =
        "JSON array of travelers: [{\"first_name\":\"...\",\"last_name\":\"...\",\"frequent_traveler_num\":\"...\"," +
        "\"ticket_num\":\"...\"}].";
    public const string Notes = "Notes.";
    public const string LodgingName = "The property's name, e.g. 'Hotel Borg'.";
    public const string CheckInDate = "Check-in date, yyyy-MM-dd.";
    public const string CheckOutDate = "Check-out date, yyyy-MM-dd.";
    public const string CheckInTime = "Check-in time, HH:mm, local.";
    public const string CheckOutTime = "Check-out time, HH:mm, local.";
    public const string StreetAddress = "Street address.";
    public const string Confirmation = "Confirmation number.";
    public const string Phone = "Phone number.";
    public const string RoomType = "Room type.";
    public const string Guests = "Number of guests.";
    public const string LodgingCost = "Total cost as text, with its currency, e.g. '€540'.";
    public const string NoteTripUuid = "The trip uuid to add the note to.";
    public const string NoteTitle = "Note title.";
    public const string NoteText = "Note body.";
    public const string NoteDate = "The date the note belongs to, yyyy-MM-dd.";
    public const string NoteTime = "Time, HH:mm, local.";
    public const string NoteAddress = "The address the note refers to.";
    public const string NoteUrl = "A related URL.";
    public const string FieldsJson = "JSON object of TripIt fields (tripit_describe_plan_fields lists them).";
    public const string ChangesJson = "JSON object of the TripIt fields to change; a null removes a field.";
    public const string SegmentUuidToChange = "A segment uuid (segment_uuid in an itinerary line), to change only that leg.";
    public const string SegmentUuid = "The segment uuid (segment_uuid in an itinerary line).";
    public const string SegmentPlanType = "The plan's type: air, rail, transport or cruise.";
    public const string SegmentObjectUuid = "The plan's object uuid (object_uuid in the same itinerary line).";
    public const string MoveToTrip = "The trip uuid to move it to; leave out to move it to Unfiled Items.";
    public const string RawPath =
        "Path beginning with '/api/v2/', e.g. '/api/v2/list/trip'. No '..', percent-encoding, '?' or '#'.";
    public const string RawQueryJson = "Optional query parameters as a JSON object, e.g. {\"past\":\"true\"}.";

    // ── PowerShell commands ──────────────────────────────────────────────────

    public const string ConnectCommand =
        "Signs in to TripIt in a real browser and stores the resulting session. Launches the Playwright-based capture " +
        "(tools/extract-session.js), where the person signs in to TripIt themselves; the command never takes the " +
        "password. The cookie and CSRF token are saved in the chosen -StoreLocation.";
    public const string AppConfigCommand = "Gets the TripIt web app's configuration and feature flags. Read-only.";
    public const string GtmDataCommand = "Gets the TripIt web app's Google Tag Manager (analytics) data layer. Read-only.";
    public const string ProAlertCommand = "Lists the signed-in account's TripIt Pro alerts and account notices. Read-only.";
    public const string ProfileCommand = GetProfile;
    public const string PurchasedProductCommand = GetPurchasedProducts;
    public const string TravelerProfileCommand =
        "Gets the signed-in account's own traveler profile: loyalty and frequent-traveler programs, known traveler and " +
        "redress numbers, passport and license details, and seat and meal preferences, as TripIt stores them. " + "Document and membership numbers are returned in full, not masked. Read-only.";
    public const string GetTripCommand =
        "Lists TripIt trips, or gets one trip with all of its plans. Without -Uuid it lists upcoming trips (past trips " +
        "with -Past), one page at a time; -All pages through every trip. " + WhoseTripsCommand + " With -Uuid it " +
        "returns a TripDetail whose Itinerary lists flights, lodging, cars and other plans in order, whoever travels " +
        "on it. Read-only.";
    public const string GetItineraryCommand =
        "Gets the chronological itinerary of a trip, or of every upcoming trip: one ItineraryItem per flight leg, hotel " +
        "stay, car rental, note and so on, with local times, time zones and confirmation numbers, each with TripName and " +
        "TripUuid. " + WhoseTripsCommand + " A trip piped in from Get-TripItTrip, or named by -TripUuid, is read " +
        "whoever travels on it. Read-only.";
    public const string GetObjectCommand =
        "Gets TripIt travel objects (flights, lodging, cars, notes, ...). -Type and -Uuid get one object with every " +
        "field TripIt holds; -TripUuid lists a trip's objects; -Unfiled lists Unfiled Items. Objects come back as " +
        "PSCustomObjects (empty fields removed) with an added ObjectType property. Read-only.";
    public const string SearchTripCommand =
        "Searches trips by name, location, description or start date (case-insensitive), in upcoming and, unless " +
        "-UpcomingOnly, past trips. " + WhoseTripsCommand + " Read-only.";
    public const string FindReferenceCommand =
        "Looks up airports, airlines, places, countries, states or street addresses with TripIt's own autocomplete. " +
        "Read-only.";
    public const string GetParticipantCommand = "Lists the people a trip is shared with, and their roles. Read-only.";
    public const string AddParticipantCommand =
        "Shares a trip with people by email. TripIt emails each address an invitation. Checks every address and the " +
        "role, then asks before sending (-WhatIf only describes; -Confirm:$false skips the question).";
    public const string SetParticipantCommand = "Changes a participant's role on a trip (Viewer, Editor or Traveler).";
    public const string RemoveParticipantCommand =
        "Removes a participant from a trip so they no longer see it; the owner cannot be removed. Asks first " +
        "(-WhatIf only describes; -Confirm:$false skips the question).";
    public const string MergeTripCommand =
        "Merges one trip into another; the source trip is deleted. Asks first, naming both trips (-Confirm:$false skips " +
        "the question; -WhatIf only describes). The source is read again just before the merge, and nothing is merged if " +
        "its name has changed since it was shown.";
    public const string NewTripCommand =
        "Creates a TripIt trip. The person travels on it unless -NotTraveling, and it is private (not shared with the " +
        "Inner Circle) unless -ShareWithInnerCircle.";
    public const string SetTripCommand =
        "Changes a trip's name, destination, dates, description, sharing or whether the owner travels on it; only the " +
        "parameters given change.";
    public const string RemoveTripCommand =
        "Permanently deletes a trip and every plan in it. Asks first, naming the trip, its dates and how many plans go " +
        "with it (-Confirm:$false skips the question; -WhatIf only describes). The trip is read again just before the " +
        "delete, and nothing is deleted if its name has changed since it was shown.";
    public const string NewPlanCommand =
        "Adds a plan (flight, hotel, car, note, ...) using TripIt field names. -Fields takes a hashtable, object or JSON " +
        "string, e.g. @{ supplier_name='Hotel Borg'; StartDateTime=@{date='2027-01-18';time='15:00'}; " +
        "EndDateTime=@{date='2027-01-21'} }. Get-TripItPlanSchema lists the fields per type.";
    public const string SetPlanCommand =
        "Changes fields of a plan; everything not mentioned is kept. Nested objects merge " +
        "(@{StartDateTime=@{time='16:00'}} changes only the time); $null removes a field. -SegmentUuid targets one leg " +
        "of a flight, train, transfer or cruise.";
    public const string RemovePlanCommand =
        "Permanently deletes a plan, or one segment (leg) of it. -SegmentUuid deletes one leg of the plan named by -Type " +
        "and -Uuid, and only if the leg belongs to that plan. A piped itinerary item supplies -Type and -Uuid. Asks " +
        "first (-WhatIf only describes; -Confirm:$false skips the question).";
    public const string MovePlanCommand = "Moves a plan to another trip, or to Unfiled Items with -Unfiled.";
    public const string MoveMisfiledPlanCommand =
        "Moves bookings for other people out of the person's own trips into trips of their own. Finds plans TripIt " +
        "filed into an upcoming trip the person travels on although they are not among the plan's travelers (family " +
        "members' flights they forwarded), and moves each into a trip they plan but do not travel on: an existing one " +
        "for the same people whose dates overlap, else a new one named '<YYYY>-<MM>: <names> <destination>', shared with " +
        "their Inner Circle. Plans it cannot place for sure are left where they are and reported in Skipped. It moves " +
        "without asking unless -Confirm is given; -WhatIf moves nothing. Writes one result: Moved, NotMoved (declined, or -WhatIf) and Skipped.";
    public const string PlanSchemaCommand =
        "Lists the fields TripIt accepts for a plan type, or for every type without -Type. Needs no TripIt call.";
    public const string RawCommand =
        "Performs an authenticated GET against a path on www.tripit.com and returns the raw JSON body as a string: an " +
        "escape hatch for endpoints with no command of their own. Some TripIt GETs change data (such as v2/move). Pipe " +
        "it through ConvertFrom-Json for objects, e.g. Invoke-TripItRaw -Path '/api/v2/list/trip' | ConvertFrom-Json.";
    public const string SyncSecretCommand =
        "Pushes the stored TripIt session cookie and CSRF token to a GitHub repository as the Actions secrets " +
        "TRIPIT_COOKIE and TRIPIT_CSRF, through the gh CLI, which must be installed and signed in (gh auth status).";

    // ── PowerShell parameters ────────────────────────────────────────────────

    public const string ProfileRefParameter = "The participant's ProfileRef, from Get-TripItParticipant.";
    public const string RawPathParameter = "Path on www.tripit.com starting with '/', e.g. '/api/v2/list/trip'.";
    public const string RepositoryParameter = "The GitHub repository, owner/name.";
    public const string ParticipantEmailParameter = "Email addresses to invite. Each gets an invitation email from TripIt.";
    public const string SearchTextParameter = SearchText;
    public const string MergeSourceParameter = "The trip to merge from (it is deleted).";
    public const string MergeDestinationParameter = "The trip to merge into (it is kept).";
    public const string PlanFieldsParameter = "TripIt fields as a hashtable, object or JSON string (Get-TripItPlanSchema lists them).";
    public const string PlanChangesParameter = "The TripIt fields to change, as a hashtable, object or JSON string; $null removes a field.";
    public const string SegmentToDeleteParameter = "The segment (leg) to delete; it must belong to the plan named by -Type and -Uuid.";
    public const string MoveDestinationParameter = "The trip uuid to move the plan to.";
    public const string UnfiledParameter = "List or move to Unfiled Items instead of a trip.";
}
