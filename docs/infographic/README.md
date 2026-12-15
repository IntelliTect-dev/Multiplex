# Multiplex at a glance

A two-page infographic for people who have not seen Multiplex
([#424](https://github.com/IntelliTect-dev/Multiplex/issues/424)). The project
[README](../../README.md) shows it near the top.

| File | What it is |
|---|---|
| `multiplex-1-overview.svg` | Page 1: what Multiplex is and what it gives you. The source |
| `multiplex-2-services.svg` | Page 2: the service catalog, with each service's status. The source |
| `multiplex-1-overview.png`, `multiplex-2-services.png` | The pages as pictures, 2200 x 1700, for slides and email |
| `check-layout.js` | A check that no text runs out of its box, in three fonts |

## Keeping it true

The pages state facts about the services, so they go stale when a service
changes. Update them when a service is added or removed, changes status, or
gains or loses something a card names.

- **Status** comes from the Status column of the catalog in
  [`spec/product.md`](../../spec/product.md#services): Working, Beta or In
  progress. Use those words only.
- **What each card says** comes from that catalog row and the service's own
  README, never from memory.
- **Page 1's header counts** (11 services, 3 Working, 6 Beta, 2 In progress)
  count every service in the catalog. Google Maps and Grammarly are two
  services each, shown as one card with "either way".

## Rules for the pages

- No scripts, no external fonts, pictures or links: GitHub shows the SVG as a
  picture and drops them. Fonts are the reader's own (`Segoe UI`, the Apple
  and Roboto system fonts, then Arial).
- No company logos. Each service has a plain drawn glyph; site names are
  text.
- No personal data: no account names, email addresses, host names, IP
  addresses, tokens or trip details. Example requests stay generic.
- Each page is 1100 x 850 units, a US Letter page on its side. The smallest
  text is 14 units.
- Each page has an opaque background, so it reads the same on GitHub's light
  and dark themes.

## Editing

Edit the SVG by hand. Each card or tile is a `<g>` moved into place with
`translate()`, so the coordinates inside it start at 0,0. Text does not wrap
in SVG, so each line is its own `<text>`. Keep lines short: on a page 2 card, a
bullet holds about 30 characters.

## Checking and exporting

After every change:

1. Open the SVG in Chrome or Edge. Look at it.
2. Open the developer tools console, paste all of `check-layout.js`, and read
   the table. Every font must show 0 problems. Any problem is also printed as
   a warning that names the text. The check does not compare text with
   glyphs, or text outside a box with the top and bottom of the page: step 1
   is how those are seen.
3. Export the PNG from PowerShell:

   ```powershell
   $chrome = "$env:ProgramFiles\Google\Chrome\Application\chrome.exe"
   foreach ($page in 'multiplex-1-overview', 'multiplex-2-services') {
       $svg = (Resolve-Path "docs/infographic/$page.svg").Path
       & $chrome --headless=new --disable-gpu --hide-scrollbars --window-size=1100,850 --force-device-scale-factor=2 `
           "--user-data-dir=$env:TEMP\multiplex-infographic-chrome" `
           "--screenshot=$(Split-Path $svg)\$page.png" "file:///$($svg -replace '\\','/')"
   }
   ```

4. Open the PNG and look at it: it must be 2200 x 1700 and show the whole page.
