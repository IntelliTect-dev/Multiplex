# Gemini agent client

Adds Multiplex services to a person's Gemini as custom apps, from the home page's **Add to Gemini** button (#316). It is
a client of Gemini's own web API, not an MCP service. Gemini takes custom apps only on a personal Google account.

## What it does

| Step | Call |
|---|---|
| Read the page's tokens | `GET gemini.google.com/app` (kept 10 minutes) |
| List the person's custom apps | `SFvMZb` |
| Start a link: Gemini registers with the MCP server | `DGBTId` |
| Get the sign-in address | `StartLinkingSession` on `accountlinking-pa.clients6.google.com` |
| Read Google's notice | `GET myaccount.google.com/.../accountlinking/usage/notice` |
| Pass on the person's agreement | `DNLOOe` on `myaccount.google.com` |
| Finish the link | `GET oauth-redirect.googleusercontent.com/r/{service id}` (no cookies), then `FinishOAuth` |
| Save the app under its name | `zNDWgf` (Gemini reads the tools), then `wZoKRb` |
| Delete an app | `CXdTEd` |

The six-letter names are RPCs of `gemini.google.com/_/BardChatUi/data/batchexecute`. It never sends a chat.

## Where it came from

A recording of Gemini's Developer Mode on 2026-12-09, made with web-api-discovery on a personal test account. The recording
stays in the private capture store. The tests use its shapes with made-up values.

## Sign-in

The person signs in once at `/agents/gemini`, on Google's own page in the mirrored live browser. It is in the `google`
sign-in group (#439), so a Google account another Multiplex service uses can be chosen without a new sign-in. The session is
kept like any site session, Bitwarden included. A session Google refuses is renewed from its browser profile once per call.

## The notice

Google asks the person to agree before an app is linked. Gemini's page shows that notice in a frame that only Gemini may
open, so Multiplex reads it and shows its text on its own page, saying that the text is Google's. Only when the person presses
**Agree and continue** there does Multiplex send Google the agreement, with the names of the texts that were on view, as
Google's own page does. A notice that does not read as expected is not shown, and nothing is sent.

## Failures

Each failure falls back to Gemini's own page with the address copied. A bot check is never answered, and no call goes to Google for 15 minutes after one. While a row waits for an add, it asks Multiplex, not Google: Multiplex finishes the add, so it knows. Each add
writes one log line: the service, each call's name and status, and how it ended (no tokens, no account data).

## Not proven

The first real add is the first test against the real site from a server. The recording came from a browser. Whether Google's
"Continue as" with a work account shows Gemini, or a page that Multiplex does not know, is not known either.
