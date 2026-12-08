# ChatGPT agent client

Adds Multiplex services to a person's ChatGPT account as custom MCP connectors, from the home page's
**Add to ChatGPT** button (#316). It is a client of chatgpt.com's own web API, not an MCP service.

## What it does

| Call | chatgpt.com endpoint |
|---|---|
| List the person's connectors, and which are connected | `GET /backend-api/ps/plugins/list?scope=USER`, `POST /backend-api/aip/connectors/links/list_accessible` |
| Create a connector with its icon | `POST /backend-api/aip/connectors/mcp/oauth_config`, then `POST /backend-api/aip/connectors/mcp` (icon inline as a `data:image/png;base64,` URL) |
| Get the address where the person signs in to it | `POST /backend-api/aip/connectors/links/oauth` |
| Finish that sign-in from the return address | `POST /backend-api/aip/connectors/links/oauth/callback` |
| Delete a connector | `DELETE /backend-api/aip/connectors/{id}` (not Uninstall, which only disables it) |

It never sends chat messages. Those need per-message Sentinel, proof-of-work and Turnstile answers, and
Multiplex does not compute them.

## Where it came from

The web-api-discovery skill recorded the connector steps on 2026-12-06 (findings on #316). Its code
generator produced a client from that recording's scrubbed reference. This client keeps only the calls
and fields above, trimmed by hand from that output. The recording itself stays in the private capture
store.

## Sign-in

The person signs in to ChatGPT in their own browser, opens `https://chatgpt.com/api/auth/session`, and
pastes what it shows on Multiplex's `/agents/chatgpt` page. Multiplex keeps the access token, the account
id and the expiry, encrypted for that person alone. It never signs in to ChatGPT itself, so it never meets
ChatGPT's bot checks. When ChatGPT refuses the token, Multiplex forgets it and asks for a new one.

## Finishing the sign-in

ChatGPT's own return page (`/connector_platform_oauth_redirect`) finishes only a sign-in that ChatGPT's UI started:
it reads state ChatGPT keeps in the browser, and otherwise shows "Missing OAuth callback data" (#360). So for a
sign-in the button started, Multiplex remembers the authorize address's `state` for that person. When Multiplex's
own authorization server grants it, Multiplex posts the return address to ChatGPT's callback itself, with the
person's stored sign-in, and shows its own page saying whether the service is connected. Each add writes one log
line: the service, each ChatGPT call's status, and how it ended (no tokens, no account data).

## Failures

Every failure falls back to the old flow: ChatGPT's page opens and the address is copied. A 401 means the
sign-in expired, a 403 or an HTML page means a bot check (never retried), and an unexpected answer means
ChatGPT changed its API.
