# Pushover

Sets up a [Pushover](https://pushover.net/) account: lists its devices and
applications, registers a desktop (web browser) device, and creates an
application (an API token for sending notifications). It uses pushover.net's
own account pages over HTTPS. There is no browser, and no page script.
Pushover has no API for creating applications, so this is the only way to
create one without a person at the website.

It does not send notifications. An application's token does that, with
Pushover's [message API](https://pushover.net/api).

- Issue: https://github.com/IntelliTect-dev/Multiplex/issues/406

## What it does

| Operation | C# client | MCP tool (`/pushover/mcp`) | PowerShell |
|---|---|---|---|
| Sign in with e-mail, password and (if set) two-factor code | `SignInAsync` | the connect page's sign-in form | `Connect-Pushover [-Credential] [-TwoFactorCode]` |
| Check that a saved session still works | `IsSessionValidAsync` | (the host's session refresher) | |
| List devices | `GetAccountAsync` | `pushover_get_account` | `Get-PushoverDevice` |
| List applications | `GetAccountAsync` | `pushover_get_account` (names only) | `Get-PushoverApplication` |
| Register a desktop device | `RegisterDesktopDeviceAsync` | `pushover_register_device` | `Register-PushoverDevice -Name` (`-WhatIf`) |
| Create an application | `CreateApplicationAsync` | `pushover_create_application` (no token) | `New-PushoverApplication -Name [-Description] [-Url] -AcceptTerms` (returns the token) |

The PowerShell module is built from `src/Pushover.PowerShell`:

```powershell
dotnet build services/Pushover/src/Pushover.PowerShell
Import-Module (Get-ChildItem services/Pushover/src/Pushover.PowerShell/bin -Recurse -Filter Pushover.psd1 | Select-Object -First 1).FullName
Connect-Pushover
New-PushoverApplication Codi -Description 'Notifications from Codi' -AcceptTerms
```

`Connect-Pushover` asks for the password when it can. In a session that cannot
ask (input redirected, `-NonInteractive`, CI), it fails at once and says to pass
`-Credential`. The session lives only in that PowerShell process.

## Secrets

- The password is sent to pushover.net once, at sign-in, and never stored or
  logged. Multiplex keeps only the site's session cookies, encrypted, like
  every other signed-in service.
- The account id is a hash of the user key. The user key itself is never
  stored or returned.
- `CreateApplicationAsync` returns the new token, for a caller that stores it
  (a script). The MCP tools do **not** return it: a chat is no place for a
  token. They do not return an application's page address either, because
  its id is the token's first characters. They point to the Pushover
  dashboard, where the person opens the application to read its token.
- `pushover_register_device` returns the device's one-time sign-in link,
  because the person must open it on that computer. Whoever opens it first
  gets the device.

## Requests

The host sends every request through one `SiteGate` for pushover.net: one
request at a time, about a second apart, at most 60 an hour and 300 a day. A
403, 429 or 503 answer stops the call, and nothing is retried.

Signed out, pushover.net shows `/` and `/clients/desktop` as public pages
(200), not a redirect. A page that links to `/login` and not to `/logout` is
read as signed out. A session is removed only on that sign; any other doubt
leaves it in place.

## Terms of Service

Pushover asks the account's owner to accept its
[Terms of Service](https://pushover.net/terms) for each new application.
`CreateApplicationAsync` and the MCP tool refuse to run unless the caller says
the owner accepts them (`acceptTerms` / `accept_terms`).

## How the pages work

From the signed-in recording of 2026-12-11. Each form is a Rails form: the
client reads the page for its `authenticity_token`, then posts it back with the
session's cookies. The answer is a redirect; where it goes says whether it
worked.

| Step | Page | Post | Success |
|---|---|---|---|
| Sign in | `GET /login` | `POST /login/login` (`user[email]`, `user[password]`) | 302 to `/` |
| Devices and applications | `GET /` | | the dashboard |
| Register a desktop device | `GET /clients/desktop` | `POST /devices/register_browser` (`device[name]`) | 302 to `/desktop_login/<one-time token>` |
| Create an application | `GET /apps/build` | multipart `POST /apps/create` (`application[...]`, terms ticked) | 302 to `/apps/<id>-<slug>`, whose page shows the token |

Pushover creates applications only once the account's e-mail address is
verified. Its verification e-mail can land in Spam.

The two-factor step was not in the recording (the account has no two-factor
code). The client handles a page that asks for a code, but that path is
unproven against the real site.

## Icon

`src/Multiplex.Web/wwwroot/icons/pushover.png` (256x256, at most 10 KB) is the
64x64 frame of the icon pushover.net's home page declares,
`https://pushover.net/favicon.ico`, scaled to 256x256 pixel for pixel. To
refresh it, fetch the same URL again and fit it the same way.
