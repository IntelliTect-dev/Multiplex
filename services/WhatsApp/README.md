# WhatsApp

Reads and searches the chats of a person's own [WhatsApp](https://www.whatsapp.com/) account, gets the photos, voice
messages and files in them, and sends a text message. Audio and video calls are not covered.

**Beta.** WhatsApp has no API for a personal account, so this works in WhatsApp Web's own page, which can change without
notice. [WhatsApp's terms](https://www.whatsapp.com/legal/terms-of-service) do not allow automated or bulk messaging, and
WhatsApp can restrict or ban an account. Nobody outside WhatsApp can promise that it will not.

## Tools

At `/whatsapp/mcp`, for the signed-in person's own account:

| Tool | What it does |
|---|---|
| `whatsapp_list_chats` | Lists chats with people and groups, by name or phone number, unread only, or archived |
| `whatsapp_read_messages` | One chat's messages: the newest ones first, then earlier pages |
| `whatsapp_search_messages` | Searches the text of all chats, or of one chat |
| `whatsapp_get_media` | A message's photo, video, voice message, sticker or file, up to 5 MB |
| `whatsapp_send_message` | Sends one text message to an existing chat. The first call shows the chat and the text; only a second call with its token sends |

- Reading opens no chat, so nothing is marked read.
- Chats the person locked in WhatsApp are never shown.
- A message is sent once. When WhatsApp does not confirm it, the answer says that it may have been sent. Each of the
  person's own messages has a status (pending, sent, delivered, read or failed) that tells later.
- WhatsApp Web holds the messages it copied to this linked device. Older ones can be missing; the phone has them all.
- WhatsApp keeps a photo or file on its servers for a few weeks. In a trial, files up to 17 days old came back, and files
  of 23 days and older did not.

## PowerShell

The `WhatsApp` module needs PowerShell 7.6 or later and Google Chrome.

```powershell
Import-Module ./services/WhatsApp/src/WhatsApp.PowerShell/bin/Debug/net10.0/WhatsApp.psd1

Connect-WhatsApp                      # once: scan the QR code with the phone
Get-WhatsAppChat -Unread
Get-WhatsAppMessage 'Hiking club' -First 50
Find-WhatsAppMessage 'dinner reservation'
Get-WhatsAppMessage 'Hiking club' | Where-Object MimeType | Save-WhatsAppMedia -OutputPath ~/Pictures
Send-WhatsAppMessage 'Hiking club' 'I will be there at 9.'
```

| Command | What it does |
|---|---|
| `Connect-WhatsApp` / `Disconnect-WhatsApp` | Links this computer with a QR code, or removes the sign-in from it |
| `Get-WhatsAppChat` | Lists or finds chats |
| `Get-WhatsAppMessage` | Reads a chat's newest messages |
| `Find-WhatsAppMessage` | Searches all chats, or the ones named or piped in |
| `Save-WhatsAppMedia` | Saves photos, videos, voice messages and files, up to 64 MB each |
| `Send-WhatsAppMessage` | Sends one text message, after asking. It needs the chat's whole name or its id |

- The commands run Chrome without a window, on a profile of its own in `~/.multiplex/whatsapp-profile`. Anyone who can
  read that folder can use the account. The first command of a session takes about 10 seconds; the browser closes a
  minute after the last one, or when PowerShell exits.
- One PowerShell session at a time can use it, because Chrome allows one process on a profile.
- It is a linked device of its own, separate from the server's.

## How it works

- WhatsApp Web talks to WhatsApp over one encrypted WebSocket, so there is no request to replay. The page keeps the
  chats, the messages and a search index, and [`WhatsAppPage.js`](src/WhatsApp/WhatsAppPage.js) asks its modules for
  them. It is the only place that knows WhatsApp's page. When a module is gone, every tool says that the service needs
  updating.
- The server keeps the page open for a minute after a call (`WhatsAppPageKeeper`), one call at a time for each account.
  It closes the page sooner when a sign-in or sign-out needs the profile.
- The browser profile is the sign-in. The server stores it in the person's own folder, like every site's profile, and
  stores no WhatsApp key, message or contact anywhere else. It keeps the account's phone number, to show the person which
  account is connected. Logs and folder names have a hash of the number, which someone who reads them could still guess.

## Sign-in

The connect page shows WhatsApp Web's own page in the mirrored live browser. The person scans its QR code with the
phone, or chooses **Log in with phone number** when the page is open on that phone. The owner approved this browser use
for this service on 2027-01-02. The server then shows in WhatsApp, Settings, Linked devices. Logging it out there ends the
connector's access.

## Tests

`tests/WhatsApp.Tests` covers the client and the commands against an invented account.
`tests/Multiplex.Tests/Services/WhatsApp` covers the tools on the real host, and runs the page script in a real browser
on a stand-in for WhatsApp Web's page. Nothing in the tests reaches WhatsApp, and every name and message in them is
invented.

## Icon

`src/Multiplex.Web/wwwroot/icons/whatsapp.png` (256x256, at most 10 KB) is web.whatsapp.com's own touch icon,
`https://static.whatsapp.net/rsrc.php/yI/r/EoOh62-jiPS.webp`, scaled to 256x256 and reduced to a palette.
