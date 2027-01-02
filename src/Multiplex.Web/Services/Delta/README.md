# Delta service (`/delta/mcp`)

The MCP side of [`services/Delta`](../../../../services/Delta/README.md). The tool descriptions come from `DeltaDocs`,
which the PowerShell commands share. It is **Beta** until the first real reimbursement request succeeds.

One connector, whose Delta sign-in is optional (#579). Until then the tools that need it were a second connector, Delta
SkyMiles at `/delta-skymiles/mcp`. That address now answers with the new one, and its saved sign-ins moved here.

| Tool | Kind | Without a Delta sign-in |
|---|---|---|
| `delta_search_flights`, `delta_price_calendar`, `delta_flexible_dates` | read | works, priced as a guest |
| `delta_get_trip` | read | works |
| `delta_find_trip`, `delta_reimbursement_form_options` | read | works; never uses the sign-in |
| `delta_request_reimbursement` | change, confirm step: files a real claim with Delta | works; never uses the sign-in |
| `delta_get_account`, `delta_list_trips`, `delta_prepare_booking`, `delta_preview_cancel` | read | answers with the sign-in page |
| `delta_cancel_trip` | change, confirm step: cancels a real booking | answers with the sign-in page |

The person signs in on the connect page, or later at `/connect/delta?p=direct`, for every app they connected. Delta ends a
sign-in after about 30 minutes. The connections stay, as a guest, until the person signs in again. With sign-ins to several
Delta accounts, a connection that names none acts as the one the person chose there, and as none until they choose.

Confirm tokens are bound to the calling Multiplex person (`multiplex:user`), to every
argument, and to each receipt's SHA-256 (a cancel: to the Delta account and the refund shown). A call from this machine without a token, which the
host allows for services that need no account, shares one local key. Used tokens are
remembered in memory only, so a restart within a token's five minutes would accept it once
more. Delta has no protection against a duplicate claim (see the service README).

Receipts arrive as `content_base64` in each `expenses` entry. A page for uploading receipt
files from a browser would suit clients that can't produce a file's bytes; it isn't built yet.

## Icon

See [`services/Delta/README.md`](../../../../services/Delta/README.md#icon).
