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
| `GoogleSignIn` | The sign-in group every Google service names (`google`), and how every Google service names an account (its email, lower case). |

Who uses it today: Google Maps. Google Photos is next. Google Flights still has its
own copy of this plumbing (`services/GoogleFlights/src/GoogleFlights/Wire`) and
moves onto this project in #431.

## One Google sign-in for every Google service (#439)

A person signs in to Google once in Multiplex, and every Google service uses that
sign-in, as a browser does. A Google service's sign-in definition joins by setting
`SignInGroup => GoogleSignIn.Group` and naming each account `GoogleSignIn.AccountId(email)`.
The host then keeps one browser profile per person and Google account for the whole
group. When the person connects a second Google service, its connect page offers
"Continue as" the Google account they already signed in to. That opens the shared
profile on the new service's own page and captures its session, with no second
Google sign-in. Each service still stores its own session (what it needs to call
its site). If Google signs the account out, every Google service's session for it
ends together, and the person signs in once more.

Google Maps (signed in) is in the group today. Google Photos and any later signed-in
Google service join it the same way.

Rule for a new Google service: put only what is specific to that site in its own
library. Anything a second Google site would need goes here, with a test.
