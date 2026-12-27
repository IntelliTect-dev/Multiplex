# Google Takeout

Follows the exports of a [Google Takeout](https://takeout.google.com/) account: the copies of a person's own Google data
that Google prepares as files to download. An assistant can list what can be exported, start an export, follow it and cancel it.

**Beta: unproven until the owner signs in once.** The calls below come from a capture of the site's own page with a
test account (2026-12). The tests use invented data in the same shapes. No call has been made outside a browser yet, and
Google's page has not yet started an export in the server's browser.

## Tools

At `/googletakeout/mcp`, for the signed-in person's own account:

| Tool | What it does |
|---|---|
| `googletakeout_list_products` | Lists the Google products that can be exported. With a `productId`, lists that product's parts, such as Google Photos albums |
| `googletakeout_list_exports` | Lists the exports of about the last 30 days, and the exports that Google repeats by itself |
| `googletakeout_get_export` | One export: status, progress, dates, products, sizes, and its files with the downloads used |
| `googletakeout_cancel_export` | Cancels an export that is still in progress, after a confirm step |
| `googletakeout_create_export` | Starts one export of the products named, after a confirm step and a notice on the owner's phone |

Not built:

- **Choosing albums, folders or formats** for an export. Each product is exported whole, in Google's default formats.
- **Repeating exports, and delivery to Drive, Dropbox or Box**, on purpose: an export must not leave the account unseen.
- **Canceling a schedule** is not built. The person does that on Takeout's own page.
- **Downloading** stays with the person. Google asks for their passkey or password first. The tools give the address of
  Takeout's own page, `https://takeout.google.com/manage`.

## How it works

Each tool call opens `https://takeout.google.com/` once, with the person's stored cookies. The page names the signed-in
account (`WIZ_global_data.oPEP7c`), and holds the token the calls need (`SNlM0e`) and the product list. If the page names
another account than the stored one, nothing is read or changed.

The calls are `POST /_/TakeoutUi/data/batchexecute?rpcids=<id>`, with the headers `x-same-domain: 1` and
`x-goog-ext-525002608-jspb: [215]`:

| Call | Arguments | Answer |
|---|---|---|
| `OIek4b`, the products' parts | `[[listId]]` | `["ac.t.lcr", [[listId, productId, [[choiceId, name], ...]], ...] or null, done]`; asked again until `done` |
| `fhjYTc`, the exports | `[]` | `[[[null, export], ...], null, [schedule, ...] or null, accountId, ...]` |
| `jODH4c`, one export | `["ac.t.saq", exportId]` | `[export]` |
| `PYuuZe`, cancel | `["ac.t.ct", exportId]` | `["ac.t.ctr", 2]` |

- **The product list** is in the page, in an `AF_initDataCallback` block: the products at `[0][0]`, the list id at
  `[0][2][0][0]`. Each product is `[productId, name, icon, categories, ...]`, and position 10 is 1 when Takeout leaves it
  unticked.
- **An export** has 34 positions: 1 id, 6 bytes, 7 products, 8 files, 9 percent, 18 destination code (5 is a link by email, the only one seen), 21 canceled,
  22 created, 23 finished, 24 expires, 27 the report file (in the list only), 29 in progress, 32 the largest file size.
  A canceled export also says 100 percent, so position 21 is read first.
- **A schedule** is `[scheduleId, 6, 6, 1, date]`. The capture had one, before its first export, so which number counts the
  exports left is unknown. The tools return only the id and the date.
- **Limits of Google's:** an export's files can be downloaded for about 7 days, 5 times each.
- Cookies go only to `takeout.google.com`, over HTTPS. A cancellation is sent once and never repeated: if its
  result cannot be read, the error says that it may have reached Google.
- Every request goes through one `SiteGate` (at most one or two a second, 300 an hour, 2,000 a day). A `429` or a
  "sorry" page pauses every call.
- Google's answers also hold the person's account number and network address. The tools return neither.

## Starting an export

Google's page sends a bot-check token (BotGuard) with the call that starts an export (`U5lrKc`). This service never computes,
copies or replays that token. Google's own form runs in the server's windowed Chrome, on the person's saved profile, and
sends the request itself (`src/Multiplex.Web/Services/GoogleTakeout/GoogleTakeoutCreatePage.cs`):

1. It opens `/settings/takeout/custom/<ids>?hl=en`, which ticks those products. With only unknown ids the form ticks all
   of them, so the account and the ticked products (`div[data-id]`) are compared with what was confirmed.
2. It presses **Next step**, sets the file size, and presses **Create export** once.
3. Every call of the page (`batchexecute`) is held in the browser and read. One request to start an export leaves, only after that press, and
   only if it names exactly the confirmed products, whole, once, as `.zip`, in that size, with a link by email, and holds the
   recorded values in the positions whose meaning is unknown. Any other is stopped. After the press, so is a call that the
   form was not seen to make. If the page posts anything else to Takeout after the press and no answer comes, the error says
   that the export may have started. A post to another host, and requests of a pop-up or a worker, would not be noticed; the form was not seen to start an export with any of them.

- **The request** is `["ac.t.st", [[[productId], ...], "ZIP", null, 5, null, fileBytes, 1, null, 1, null, "0"], null, token]`,
  and the answer is `["ac.t.star", export]`.
- **A sign-in, a passkey or a check** that Google asks for on the way ends the call, with nothing started. Nothing answers it.
- **If no usable answer comes** once the request has left, or Google answers with an error, the error says that the export may have started. It is never sent again.
- **The phone notice** goes to the server's owner through Pushover before the export starts, and names the products, not the
  account. If it cannot be sent, nothing starts. It uses `PUSHOVER_APP_TOKEN` and `PUSHOVER_USER_KEY`, which the scheduled jobs
  already read from `~/multiplex/pushover.env`. On a server with several people, the owner gets the notice for everyone's exports.
- **The browser** must have a window (`Multiplex:Sites:googletakeout:Headless` is `false`).

## Sign-in

The connector signs in on Google's own page in the mirrored live browser, and the server renews the session in its
browser when Google ends it. The owner approved both for this service on 2026-12-27, and also approved Google's own page
in the server's browser for starting exports. It shares the one Google sign-in (#439), so a person already signed in for
Google Maps can continue as that account. The saved cookies cover the whole Google account; they are stored encrypted
and never logged.

## Icon

`src/Multiplex.Web/wwwroot/icons/googletakeout.png` (256x256, at most 10 KB) is the only icon that Takeout's page links
to, `https://www.google.com/favicon.ico`, scaled up from 32x32 and reduced to a palette.
