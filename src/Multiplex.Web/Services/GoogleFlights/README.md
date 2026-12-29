# Google Flights service

The MCP tools at `/google-flights/mcp`: `search_flights`, `get_return_flights`,
`get_booking_options`, `get_date_grid`, `get_price_graph`, `lookup_airport` and
`lookup_airline`. They are thin wrappers over the Google Flights client in
`services/GoogleFlights/`, where everything else lives: the client, its docs,
the protocol field maps, the references and the tests. Start with
[its README](../../../../services/GoogleFlights/README.md).

- `GoogleFlightsTools.cs`: the tools, thin adapters that map arguments in and
  JSON out. Parameters go through the client's `SearchParameters` and
  descriptions come from its `GoogleFlightsDocs`, so the PowerShell commands
  take the same inputs and say the same things. Flights come from the
  library's `GoogleFlightsOperations` as a `FlightListing`, in the one order
  the PowerShell commands use too (#232), and failures are classified there
  (`GoogleFlightsFailure`). In Google's own order the list is Google's best
  flights, then the rest by fewest stops, price and departure time, since
  Google lists the rest by price alone; a sort asked for is kept as the page
  gives it. A tool's flight list holds at most 30 flights
  (`FlightListing.MostInOneAnswer`), with `total_flights` and, when there are
  more, `more_flights` saying how to narrow the search (owner's decisions,
  #134: a busy route's full list is past an AI's limit for one tool answer).
  The PowerShell commands return every flight, in the same order.
  `get_booking_options`, and `get_date_grid` and `get_price_graph` when the
  page did not show its view, answer normally with `available: false`, a reason, the
  Google Flights link and the next step, not with a tool error, which Claude
  shows as a failed step (#140). They never return an empty `options` or
  `prices` list, so "not available" cannot be read as "none found".
- `GoogleFlightsServiceRegistration.cs`: one shared client for the whole
  server, so its cache, pacing and refusal cool-down cover every request. It
  sets a browser reader on the server's `SiteBrowserManager` (#464, #469) for the
  Date grid and Price graph: Chrome with a window (`Multiplex:Sites:google-flights:Headless`
  is false), a throwaway profile per read, and the client's own limits for browser reads.
  Settings come from the `GoogleFlights` section (`Currency`, `Region`,
  `CacheMinutes`).

The endpoint needs no sign-in, so it answers only requests from this PC unless
`Multiplex:PublicOpenEndpoints` lists `google-flights`.

These files move into `services/GoogleFlights/` with the host-contracts work in
#83.

## Icon

`wwwroot/icons/google-flights.png` (256x256, at most 10 KB), the icon Google Flights' own page declares (`<link rel="icon" sizes="192x192">`), from `https://www.gstatic.com/images/branding/product/2x/travel_flights_96dp.png`. It is fitted to 256x256 and at most 10 KB, the one file ChatGPT's "Add custom MCP server" form takes as an app's icon (#138). Clients that read `serverInfo` show it beside the service, with its title and website (#135). ChatGPT shows the icon uploaded when its app is added, so upload this file in that form; ChatGPT offers no way to change it on an existing app (openai/openai-apps-sdk-examples#232). To refresh it, fetch the same URL again and fit it the same way (Phase 1 of the `web-api-discovery` skill).
