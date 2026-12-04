# Delta

Asks Delta Air Lines to reimburse expenses after a disrupted flight (a hotel,
meals, transportation), through Delta's own reimbursement form at
[delta.com/reimbursement](https://www.delta.com/reimbursement/), with one
receipt per expense. It goes straight to the form's endpoints over HTTPS: no
browser, and **no Delta sign-in** (the form needs none). It also finds a
booking's flights by confirmation number, the way the form does.

- Issue: https://github.com/IntelliTect-dev/Multiplex/issues/196 (the capture:
  #193)
- How the form talks to delta.com: [`docs/protocol.md`](docs/protocol.md)

## What it does

| Operation | C# client | MCP tool (`/delta/mcp`) | PowerShell |
|---|---|---|---|
| Find a booking's flights by confirmation number and name | `FindTripAsync` | `delta_find_trip` | `Find-DeltaTrip` |
| The form's limits, currencies, expense types, states | `GetFormLimitsAsync`, `GetStatesAsync`, `GetOptionsAsync` | `delta_reimbursement_form_options` | `Get-DeltaReimbursementOption` |
| One expense with its receipt file | `Expense`, `Receipt` | an `expenses` entry with `content_base64` | `New-DeltaExpense` |
| **File a reimbursement request** (a real claim) | `SubmitReimbursementAsync` | `delta_request_reimbursement` (confirm step) | `Request-DeltaReimbursement` (asks first; `-WhatIf`) |

A request has 1 to 10 expenses, and each expense has its own receipt. Delta
accepts jpeg, jpg, png, pdf, ppt, pptx, csv, docx, doc, xlsx and xls files. Each
file can be up to 20 MB, and all the receipts together up to 20 MB. The form is
for US and Canadian residents only. The client checks all of these rules before
it sends anything. A request that breaks one is refused, with every problem
listed, and nothing is uploaded.

To file a request, the client:
1. asks Delta for one upload slot per receipt;
2. puts each file into Delta's receipt storage;
3. submits the form, which names each file by the token Delta gave its slot.

Delta answers with a case number and writes to the email address.

## Filing is a real claim

`delta_request_reimbursement` files a real claim, so it takes the same confirm
step as TripIt's risky tools:
1. The first call checks everything, sends nothing, and returns a preview plus
   a `confirm_token`. The preview lists every value that will go to Delta, and
   each receipt by name and size.
2. Only a second call with the same arguments and that token files the claim.
   A token works once, for that exact request.

The PowerShell command asks before filing (`ConfirmImpact` High). A
non-interactive session must pass `-Confirm:$false`, and `-WhatIf` shows what
would be filed.

When a submit may have reached Delta but its outcome is unknown, the error says
Delta may have filed it. That covers a timeout or cancellation after sending, a
5xx, 408 or redirect from Delta, and an answer without a case number. Don't send it again: wait
for Delta's email with the case number. A refusal from Delta (another 4xx, or an
answer whose status isn't `SUCCESS`) and a connection that never opened say
nothing was filed. The client follows no redirects, so a receipt can't be
redirected off Delta's bucket.

**Known limit:** the host remembers which confirm tokens have been used in
memory only (`ConfirmTokens`). A server restart within a token's five minutes
would accept that token once more. Delta has no protection against a duplicate,
so a duplicate claim is possible in that narrow case. It's the same for every
Multiplex confirm step.

**Not verified live:** the submit, because testing it would file a real claim.
Everything before it was probed live on 2026-11-30: the option lists, the
address fields, the anonymous trip lookup, preparing an upload slot and turning
it into an upload address. Nothing was uploaded or filed in those probes.
Delta's answers matched the capture. The submit body follows the one the form
posted in the capture, field for field. The service is **Beta** until the
first real request succeeds.

## One library, two front ends

The MCP tool and the PowerShell commands are thin (#235). They map arguments
in and results out, and each asks before filing in its own way: the tool with
its confirm token, PowerShell with `ShouldProcess`. Everything else is in the
library (`src/Delta`), so both say the same thing:

- `ReimbursementPreview.For` checks a request and builds its preview. The
  tool's first call returns it; `-WhatIf` and the confirm prompt show it.
- `ReimbursementInput` reads text input: an expense's type and base64 receipt,
  and the flight date.
- `DeltaFailure.From` words every error a Delta call or a request can raise.
  The tool's error and the PowerShell error's message are the same text.
  (PowerShell's own errors, such as a bad parameter or `New-DeltaExpense`'s
  missing receipt file, are PowerShell's.)
- `DeltaDocs` describes the tools and the commands.

`tests/Multiplex.Tests/Services/Delta/DeltaFrontEndTests.cs` sends both the
same request, running the command in `pwsh`, and checks the preview and the
errors match word for word.

## Sign-in (not built)

Delta's sign-in is PingFederate guarded by PingOne Protect. The first step
carries a captcha response, and every silent refresh of the 30-minute token
carries a device profile. Delta's page script produces both. So signing in,
and keeping a sign-in fresh, needs that script running in a browser. Multiplex
uses a browser only where the owner has approved it, for that provider and
that use, and "Delta: sign-in" is not approved yet. Signing in would add
prefill from the account (name, address, SkyMiles number, trips); the
reimbursement itself needs none of it. [`docs/protocol.md`](docs/protocol.md)
records the flow.

## Privacy

The capture this was built from holds real booking data. Nothing from it is
committed: the tests use invented values with the same field names and shapes
(`tests/Delta.Tests/FakeDelta.cs`). The client sends Delta generic storage
names (`receipt-1`, `receipt-2`, ...) instead of a person's file names, which
often carry booking references.

## Tests

```powershell
dotnet test services/Delta/tests/Delta.Tests
dotnet test tests/Multiplex.Tests --filter "FullyQualifiedName~Delta"
dotnet build services/Delta/src/Delta.PowerShell; Invoke-Pester services/Delta/tests/Delta.PowerShell.Tests
```

None of them reaches delta.com. `DeltaFrontEndTests` needs `pwsh` (7.6, for
.NET 10) on the path.

## Icon

`src/Multiplex.Web/wwwroot/icons/delta.png` (256x256, at most 10 KB) is the
64x64 frame of the icon delta.com's home page declares,
`https://www.delta.com/favicon.ico`. It is scaled to 256x256 and reduced to a
palette (Phase 1 of the `web-api-discovery` skill). To refresh it, fetch the
same URL again and fit it the same way.
