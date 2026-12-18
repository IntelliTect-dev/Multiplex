# Google.Web

The shared base for every Google web service in Multiplex (#430). Each Google site
(Maps, Photos, Flights, and later ones such as Voice or Gmail's web app) keeps its
own library for what is specific to it, and builds on this project for what every
Google web app has in common:

| Piece | What it does |
|---|---|
| `BatchExecute` | Builds the `f.req` body for one or many RPCs, and reads the answer: the `)]}'` guard, the `wrb.fr` frames with their index, and an RPC's error frame as `SiteRpcException`. |
| `PageTokens` | Reads `at` (`SNlM0e`), `f.sid` (`FdrFJe`) and `bl` (`cfb2h`) from a page's `WIZ_global_data`. |
| `Positional` | Safe reads from Google's positional JSON arrays: a missing index or the wrong kind reads as null. |

Who uses it today: Google Maps. Google Photos is next. Google Flights still has its
own copy of this plumbing (`services/GoogleFlights/src/GoogleFlights/Wire`) and
moves onto this project in #431.

The shared Google sign-in (one sign-in for every Google service) also belongs here
once it is built; today the sign-in still lives in Google Maps.

Rule for a new Google service: put only what is specific to that site in its own
library. Anything a second Google site would need goes here, with a test.
