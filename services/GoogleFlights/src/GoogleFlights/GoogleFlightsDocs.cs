namespace Multiplex.Sites.GoogleFlights;

/// <summary>
/// The one place the operations and their parameters are described. The MCP tools' descriptions and the
/// PowerShell commands' help are both built from these strings, so they cannot drift apart.
/// </summary>
public static class GoogleFlightsDocs
{
    private const string VerifyNote =
        " Answers are cached for about 12 minutes; set verify to true when the user asks to verify, confirm, double-check or refresh.";

    // Which connector answers a flight question is the owner's decision (#492); DeltaDocs and TripItDocs say the same.
    private const string SearchRouting =
        "Use it for cash fares and to compare airlines. For prices in miles, award seats, upgrade certificates (GUC or " +
        "RUC) or a search of Delta alone, use the Delta SkyMiles connector's delta_skymiles_search_flights instead, when " +
        "it is connected, or else the Delta connector's delta_search_flights (no sign-in). Basic Economy is left out " +
        "unless the person asks for it. ";

    private const string FlexibleDatesFallback =
        " When this view is not available, Delta's own fares come from the Delta SkyMiles connector's " +
        "delta_skymiles_flexible_dates (3 days either way) and delta_skymiles_price_calendar (about five weeks) when it " +
        "is connected, or else the Delta connector's delta_flexible_dates and delta_price_calendar (no sign-in); say " +
        "that they cover Delta only. For prices in miles, use those first.";

    public const string SearchFlights =
        "Searches Google Flights for one-way or round-trip flights and lists the options for the first leg, with prices, " +
        "times, stops, layovers and airlines. " + SearchRouting + "A round trip's prices are for the whole trip. Each option has a selection: " +
        "pass a round trip's outbound choice to get_return_flights (Get-FlightReturn). Multi-city trips are not available: " +
        "Google loads them only through its page's own script; search each leg as one way instead (one-way prices). " +
        "Airports are three-letter IATA codes; look them up first with lookup_airport (Find-Airport). For flexible " +
        "dates on a round trip, use get_date_grid (Get-FlightDateGrid) or get_price_graph (Get-FlightPriceGraph) first, " +
        "then search the dates chosen. When those are not available, a person opens google_flights_url (GoogleFlightsUrl) " +
        "and presses \"Date grid\" or \"Price graph\" above the results." + VerifyNote;

    public const string GetReturnFlights =
        "Lists a round trip's return flights after its outbound is chosen, with round-trip prices. Pass the selection of " +
        "the outbound chosen. separate_tickets says when Google sells that pair as separate tickets." + VerifyNote;

    public const string GetBookingOptions =
        "Not available: Google Flights lists sellers and fares only through its booking page's own script. Given the " +
        "selection of a return flight, this answers that booking options are not available (available: false; an error " +
        "in PowerShell) with the Google Flights booking page's link, for the person to open and buy from there. Nothing " +
        "is sent to Google and nothing is booked; verify changes nothing here. A Delta flight is bought from Delta itself " +
        "(delta.com), not through this link; every other airline's flight is bought through the link.";

    private const string BrowserNote =
        " Google shows this view only through its search page's own script, so the Multiplex server opens that page in its " +
        "own Chrome, at most once every 15 minutes for both views together: ask for the one view that answers the question. verify within " +
        "those 15 minutes gives the kept answer for the same dates, with from_cache and its time. " +
        "If Google turns the browser away, the views stop for some hours. Then the answer says it is not available " +
        "(available: false) with the reason and the search page's link, where a person presses the view's button to see it. " +
        "The PowerShell commands open no browser and always say so, as an error. Not available never means no prices: " +
        "search the dates that matter one at a time with search_flights (Find-Flight) instead.";

    public const string GetDateGrid =
        "Lists a round trip's prices for each departure date by each return date, as Google Flights' Date grid shows them: " +
        "up to 7 departure dates by 7 return dates, with the cheapest pair. Give the departure and return date ranges; a " +
        "pair Google did not price is missing. Then search the chosen dates with search_flights (Find-Flight). The first choice for flexible dates a few days either way." +
        FlexibleDatesFallback +
        BrowserNote + VerifyNote;

    public const string GetPriceGraph =
        "Lists a round trip's price for each departure date, for a fixed trip length, as Google Flights' Price graph shows " +
        "them: up to 61 departure dates, with the cheapest. Give the departure date range and the trip length in days; a " +
        "date Google did not price is missing; shown_through says how far the page's graph went (about six weeks), so ask " +
        "again from the next day, 15 minutes later, for later dates. A one-way Price graph is not available yet: without a trip length this " +
        "answers that it is not available, with the search page's link. Then search the chosen dates with search_flights " +
        "(Find-Flight). The first choice for the cheapest dates across some weeks." + FlexibleDatesFallback + BrowserNote + VerifyNote;

    public const string LookupAirport =
        "Finds airports for a place name, city or code, as Google Flights' own airport box does, e.g. 'Denver', 'Paris' or " +
        "'SEA'. Returns each matching place with its airports' IATA codes, to use in the other tools." + VerifyNote;

    public const string LookupAirline =
        "Finds airlines and alliances in the client's data file by IATA code ('DL'), name ('delta') or alliance " +
        "('SkyTeam', 'Star Alliance', 'oneworld', which lists its members). Use the codes and alliance names in " +
        "search_flights' (Find-Flight's) airlines and alliances. The file is a dated snapshot; verify changes nothing here.";

    public const string Verify =
        "Ask Google again instead of using a cached answer. Set it when the user asks to verify, confirm, double-check or refresh.";

    public const string Selection = "The selection of the chosen option, exactly as a previous result gave it.";

    public const string Origin = "Departure airport: a three-letter IATA code such as SEA.";

    public const string Destination = "Arrival airport: a three-letter IATA code such as DEN.";

    public const string DepartureDate = "Departure date, yyyy-MM-dd.";

    public const string ReturnDate = "Return date for a round trip, yyyy-MM-dd. Omit for one way.";

    public const string Legs =
        "Multi-city legs, in order, each 'ORIGIN-DESTINATION-yyyy-MM-dd' (e.g. 'SEA-DEN-2026-12-15'). Multi-city trips are " +
        "not available: a search with legs answers with an error holding the Google Flights link.";

    public const string MaxStops = "Most stops allowed: any (default), nonstop, one or two.";

    public const string Airlines = "Only these airlines: IATA codes such as DL or AS. Find codes with lookup_airline (Get-Airline).";

    public const string Alliances = "Only these alliances: oneworld, skyteam or star_alliance.";

    public const string DepartAfterHour = "Earliest departure hour, 0-23, local time at the departure airport.";

    public const string DepartBeforeHour = "Departures before this hour, 1-24, local time at the departure airport.";

    public const string ArriveAfterHour = "Earliest arrival hour, 0-23, local time at the arrival airport.";

    public const string ArriveBeforeHour = "Arrivals before this hour, 1-24, local time at the arrival airport.";

    public const string MaxDurationHours = "Longest total travel time per leg, in hours.";

    public const string Cabin = "Cabin: economy (default), premium_economy, business or first.";

    public const string ExcludeBasicEconomy =
        "Leave out Basic Economy fares (such as Delta Main Basic): on by default, so prices are for the lowest fare " +
        "that is not Basic. Set false (-ExcludeBasicEconomy:$false) to include them.";

    public const string Adults = "Adults (default 1). At most 9 travelers in all.";

    public const string Children = "Children aged 2-11.";

    public const string InfantsOnLap = "Infants on a lap; no more than adults.";

    public const string InfantsInSeat = "Infants in their own seat.";

    public const string MaxPrice = "Highest price, in whole units of the currency.";

    public const string Sort = "Order: best (Google's default), price, departure_time, arrival_time or duration.";

    public const string Currency = "ISO 4217 currency for prices, e.g. USD (default), EUR, GBP.";

    public const string Region = "Two-letter country Google prices for, e.g. US (default).";

    public const string DepartureDateFrom = "First departure date to price, yyyy-MM-dd.";

    public const string DepartureDateTo = "Last departure date to price, yyyy-MM-dd: at most 6 days after the first for the Date grid (7 dates), 60 for the Price graph (61 dates).";

    public const string TripLengthDays = "Days between departure and return for a round trip's Price graph, e.g. 7. Omit for one way, which is not available yet.";

    public const string ReturnDateFrom = "First return date of the Date grid, yyyy-MM-dd.";

    public const string ReturnDateTo = "Last return date of the Date grid, yyyy-MM-dd; at most 6 days after the first (7 dates).";

    public const string AirportQuery = "What to look up: a city, airport name or code, e.g. 'Denver'.";

    public const string AirlineQuery = "An IATA code, part of a name, or an alliance. Empty lists every airline in the file.";
}
