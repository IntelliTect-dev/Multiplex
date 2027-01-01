# Grammarly service

Two connectors, both **Beta**, from [#270](https://github.com/IntelliTect-dev/Multiplex/issues/270):

- **Grammarly**, `/grammarly/mcp` -- checks text with Grammarly and applies its suggestions, as a guest: Grammarly's
  free suggestions, from Grammarly's own checker connection, with no browser, no cookies and no Grammarly account.
- **Grammarly Pro**, `/grammarly-pro/mcp` -- the same checks as the person's own signed-in Grammarly account, so
  their plan's suggestions (full-sentence rewrites and the other paid ones) come back. Connecting signs in to
  Grammarly through the live sign-in, as TripIt does. See [Grammarly Pro](#grammarly-pro).

A person adds one of the two. The paired-connector rule (the same as Google Maps): the signed-in connector offers
every tool the no-account one does, with the same shapes, so it works on its own.

It talks to Grammarly as Grammarly's free grammar-check page does. The protocol was found with the
`web-api-discovery` skill (captures of 2026-12-06, signed in and signed out, both kept out of the repository) and
then checked from a plain client with no cookies on 2026-12-06.

## Tools

| Tool | What it does |
|---|---|
| `grammarly_check` | Checks up to 20,000 characters and returns every suggestion Grammarly shows a guest, in text order: `id`, `begin`/`end` (UTF-16 positions in the text), `original`, `replacement`, `alternatives` (each with its own id), `title`, a plain-text `explanation`, `category`, `group`, `outcome` (Correctness, Clarity, ...), `fullSentenceRewrite` and `premium`. Also `overallScore` (out of 100; null for a text too short to score), `outcomeScores`, `hiddenPremiumCount` (paid suggestions Grammarly withheld; the ones it returned are not counted), `unplacedCount` (suggestions left out because their position did not match the text), `note` (what was left out and why) and `account` (null for a guest) |
| `grammarly_apply` | Applies suggestions to the text and returns the corrected text, what was applied and what was skipped with the reason. Either `ids` from `grammarly_check` (an alternative's id applies that alternative), which asks Grammarly nothing, or `all=true`, which checks the text and applies every suggestion that has a replacement |

Both are read-only: nothing is saved at Grammarly or here. A suggestion with no replacement (a hint to rephrase, say)
has a null `id`; `all=true` lists it as skipped.

### Correction ids

A correction's id carries its own edit: `g1.` then Base64Url of `[begin, end, replacement, fingerprint]`, where the
fingerprint is the first 16 hex digits of the SHA-256 of the text the edit replaces. Applying needs no second check
and the server keeps nothing between calls. An id whose span no longer holds the checked text (the text changed) is
skipped and the answer says to check again.

Edits are applied from the end of the text backwards, so every position still holds when its turn comes. When two
edits overlap (share a character, or both insert at the same point) the one listed first is applied and the other
skipped; an insertion at the edge of another edit does not clash.

## Protocol

Names and shapes only; no captured value is kept anywhere in the repository.

1. **Guest token.** `POST https://auth.grammarly.com/v4/api/oauth2/token`, JSON body
   `{"client_id":"funnel","grant_type":"urn:ietf:params:oauth:grant-type:origin"}`, `Origin: https://www.grammarly.com`.
   The answer is an OAuth token answer: `access_token`, `expires_in` (3600 seconds). The page also sends
   `x-client-type`, `x-client-version`, `x-container-id` and `x-csrf-token`; Grammarly answers without them. The
   token is kept for the process and used until 5 minutes before it expires.
2. **Checker.** `wss://capi.grammarly.com/fpws?accessToken=<token>`, `Origin: https://www.grammarly.com`. One
   connection per check. Every message is a JSON object whose `action` names it.
   - send `start`: `docid` (a new GUID), `client: "funnel"`, `clientSubtype: "general"`, `clientVersion`, `dialect:
     "american"`, `isDemoDoc: false`, `clientSupports` (`alerts_changes`, `alerts_update`,
     `full_sentence_rewrite_card`, `text_info`). The page also sends a `containerId` and `clientConfigs`; Grammarly
     answers without them.
   - receive `start`, then send `submit_ot` with `rev: 0`, `doc_len: 0` and one Quill delta inserting the whole text
     plus the line break every Quill document ends with.
   - receive `alert` (one per suggestion; the same `id` again replaces it), `remove` (withdraws one), `error` with
     `severity: "warn"` (a message the checker did not take; the check goes on), until `finished`.
3. **An alert**: `begin`/`end` is what it changes; `highlightBegin`/`highlightEnd` is only what the card underlines
   (for a missing comma, the word after it). `replacements` are labels and can be just a mark (`","`); the exact edit
   for each is `transformJson.alternatives[i].ops`, Quill operations (`retain`, `delete`, `insert`) from
   `transformJson.context.s`. The service reads the edit from the operations, spanning the first change to the last,
   and falls back to `begin`..`end` and the replacement when there are none or they do not fit the text. `free:
   false` marks a paid suggestion the account may see. One it may not see comes with `hidden: true`, no `free` and empty
   `replacements`: the service leaves it out and counts it. `extra_properties.full_sentence_rewrite: "true"` a whole-sentence rewrite;
   `minicardTitle` / `title` and `explanation` are short HTML.
4. **`finished`**: `generalScore` (-1 when the text is too short), `outcomeScores` (0 to 1 by outcome, with a
   `GeneralScore` the service leaves out) and `premiumAlertsCount`: every paid suggestion in the text, **the shown ones
   too**. In Grammarly's own editor on a paid account (capture of 2026-12-06) it equalled the paid suggestions shown,
   with none hidden; for a guest (2027-01-01) it equalled the `hidden` ones. So withheld = the `hidden` alerts, plus
   what the count has beyond the paid alerts received (#562).
5. **Errors**: `error: "not_authorized"` means the token was withdrawn: the service asks for a new one once, then
   gives up. Any other error without `severity: "warn"` ends the check.

Signed in, Grammarly's editor uses `wss://capi.grammarly.com/freews` with the `grauth` and `csrf-token` cookies and
`Origin: https://app.grammarly.com`, and starts as `client: "denali_editor"`; see [Grammarly Pro](#grammarly-pro).

## Grammarly Pro

`/grammarly-pro/mcp` needs a Grammarly sign-in: connecting it opens Grammarly's own sign-in in the live mirror,
where the person signs in (with a password, or Google, Apple or Microsoft). The sign-in hint warns that what they type
passes through this server.

- **Tools.** `grammarly_pro_check` and `grammarly_pro_apply`, with exactly the shapes of `grammarly_check` and
  `grammarly_apply` and the same client, edits and ids underneath; `mode` is `"account"`. The names differ only
  because the host keeps one tool list keyed by name for every connector, so two connectors cannot both offer a
  tool called `grammarly_check`. With both connectors added, an agent sees two differently named pairs and the
  descriptions say which one checks as the person's account.
- **Sign-in.** `app.grammarly.com` sends a signed-out browser through `auth.grammarly.com` to Superhuman's sign-in
  (`id.superhuman.com/signin`) and back. The browser counts as signed in on `app.grammarly.com` with both cookies
  set and `GET https://auth.grammarly.com/auth/v3/user` (asked from the page, with the `csrf-token` cookie as
  `x-csrf-token`) naming a non-anonymous user; its `id` is the account, `name` and `email` show who it is. The
  sign-in hosts allowed are Grammarly's, Superhuman's, and Google's, Microsoft's and Apple's sign-in pages;
  `Multiplex:Sites:grammarly-pro:AllowedNavigationHosts` replaces them when set. A renewal counts the person as
  signed out only on a `/signin` page that has loaded and shows its sign-in form, never on the address alone: a
  still-valid Superhuman session passes through `/signin` on its way back to the editor.
- **What is kept.** Checks replay only `grauth` and `csrf-token`, kept with the account id in the host's encrypted
  per-person session store. A cookie that could break the `Cookie` header (`;`, a line break) is refused. As for
  every live sign-in, the host also keeps the signed-in browser profile to renew the session, until disconnect.
- **Whose account.** Each answer's `account` has the `email` from `GET https://auth.grammarly.com/auth/v3/user` and the
  `plan` (`paid` or `free`) from `isPremium` in `GET https://subscription.grammarly.com/api/v1/subscription`, asked with
  the same two cookies and the editor's headers, and kept for an hour. It only explains a check: a refusal or no answer
  leaves that part null, is asked again after 10 minutes, and never fails the check. These two requests
  are outside the gate, because there are at most two of them per account in that time.
- **Expiry.** When Grammarly refuses the session (HTTP 401 or 403 on the handshake, or `not_authorized`), it is
  renewed once through the host's refresher (one renewal per account at a time, then a 60-second cool-down) and the
  check retried. A first 403 counts as the session ending, not as a block, so one person's expiry does not pause
  everyone; a 403 to the renewed session, or a 403 with no other session to try, pauses as usual. The renewal runs between two turns of the gate, so other
  checks do not wait on its browser. If the account is signed out, or the renewed session is refused too, the tool
  asks the person to reconnect Grammarly Pro; if the renewal could not tell (it failed, or ran moments ago), it says
  to try again. It never falls back to a guest check.
- **Pacing** is the same `SiteGate` and pause as the guest checks, shared by both connectors.

Not yet proven live (needs a real sign-in): that the page's request for `/auth/v3/user` answers as the capture did,
that this request and the subscription one answer the server with only the two cookies,
which status it gives an ended session, and that Superhuman's sign-in page
shows an address or password box (the signed-out signal).

## PowerShell

The client is its own library, `../Grammarly/` (assembly `Multiplex.Sites.Grammarly`, no ASP.NET Core), so the tools here and the PowerShell module in `../Grammarly.PowerShell/` share it (#473). The module is for PowerShell 7.6+ and checks as a guest: it has no Grammarly Pro sign-in yet.

```powershell
Import-Module ./Grammarly.psd1
(Get-GrammarlySuggestion 'She dont like rain.').Corrections
(Repair-GrammarlyText 'She dont like rain.').Text
```

| Command | Tool |
|---|---|
| `Get-GrammarlySuggestion` | `grammarly_check`; text can be piped in, one answer per text |
| `Repair-GrammarlyText` | `grammarly_apply`: with `-Id`, those corrections without asking Grammarly again; without it, every correction (`all=true`) |

## Pacing and blocks

Every check goes through one `SiteGate` for the whole host: one at a time, 1 to 2 seconds apart, at most 120 an hour
and 600 a day, waiting at most 60 seconds in line. HTTP 403 or 429 from the token service or the checker pauses every
check for 15 minutes, doubling with each refusal in a row up to 6 hours (`CircuitBreaker`); nothing is retried at once.
A check that has not finished in 60 seconds gives up and closes its connection. No answer at all is an error to try
again, not a block. The user agent is Chrome's form with `(compatible; Multiplex-Grammarly/<version>; +<this folder>)`;
Grammarly accepted it on 2026-12-06.

## Tests

- `tests/Multiplex.Tests/Services/Grammarly/`: applying ids (`GrammarlyEditsTests`), reading alerts and scores
  (`GrammarlyProtocolTests`), token renewal, timeouts and pauses over time (`GrammarlyClientTests`), and both tools
  over `/grammarly/mcp` on the real host with a fake Grammarly behind it (`GrammarlyMcpTests`). `FakeGrammarly`
  answers in Grammarly's shapes with invented text, ids and tokens only.
- Grammarly Pro: both tools over `/grammarly-pro/mcp` behind the real sign-in protection, with an in-memory session
  store and a scripted refresher: the cookies sent, renewal, signed out, no session (`GrammarlyProTests`); reading
  the account, the sign-in pages and the kept cookies (`GrammarlyProSignInTests`); renewal choices
  (`GrammarlyProSessionsTests`).
- `GrammarlyLiveTests` (`[GrammarlyLiveFact]`): one guest check against the real Grammarly, then the corrections
  applied. Opt in with `MULTIPLEX_LIVE_TESTS=1`:

  ```powershell
  $env:MULTIPLEX_LIVE_TESTS = '1'; dotnet test tests/Multiplex.Tests --filter "FullyQualifiedName~GrammarlyLiveTests"
  ```

## Icon

`src/Multiplex.Web/wwwroot/icons/grammarly.png` is Grammarly's own icon: the 256x256 PNG that `app.grammarly.com`
declares as its `shortcut icon` (`sizes=256x256`),
<https://static.grammarly.com/assets/files/c90d149dfc1236fdbd16758517b01c2c/android-chrome-256x256.png>, used as is
(9 KB). `grammarly-pro.png` is the same file.
