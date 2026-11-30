# Delta service (`/delta/mcp`)

The MCP side of [`services/Delta`](../../../../services/Delta/README.md): `DeltaTools.cs` wraps
`Multiplex.Sites.Delta.DeltaClient`. The tool descriptions come from `DeltaDocs`, which the
PowerShell commands share. The service acts for no one: connecting it is a consent page, and
there is no Delta sign-in. It is **Beta** until the first real reimbursement request succeeds.

| Tool | Kind |
|---|---|
| `delta_find_trip` | read |
| `delta_reimbursement_form_options` | read |
| `delta_request_reimbursement` | change, confirm step: files a real claim with Delta |

Confirm tokens are bound to the calling Multiplex person (`multiplex:user`). A call from this
machine without a token, which the host allows for services that act for no one, shares one
local key.

Receipts arrive as `content_base64` in each `expenses` entry. A page for uploading receipt
files from a browser would suit clients that can't produce a file's bytes; it isn't built yet.

## Icon

See [`services/Delta/README.md`](../../../../services/Delta/README.md#icon).
