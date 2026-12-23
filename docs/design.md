# ACMail design

Goals, in order: fast, updates itself, easy to read and write mail in.
The first version is mail only. No calendar.

## How it works for the person

- Two panes: the message list and the message. No ribbon.
- New mail is grouped at the top of the list, then today, then older days.
- Reply opens under the message, so what you are answering stays on screen.
- Send waits 10 seconds, with Undo. Mail cannot be recalled once Domino has it.
- Delete and Move happen at once, with Undo.
- Every main action has a one-letter key, shown on its button.
- Search is one box. It answers from the local copy, and can go on to Domino.
- Addresses outside your own mail domain are marked while writing.
- Pictures from the internet stay hidden until asked for.
- Follows the Windows light or dark setting.

Pictures of each screen are in [mockups](mockups).

## First launch

ACMail ships with no server in it. The first screen asks for:

1. the Domino REST API address, which must be `https`
2. the Domino user name and internet password

It signs in once to prove they work before saving anything. The address and user name go in
`%LocalAppData%\ACMail.Data\settings.json`, and the password goes in Windows Credential Manager.
The mail domain used to mark outside addresses is read from the signed-in account, not
typed in or built in. Settings has "Change server", which clears the saved password and the
local mail first.

The data folder is separate from the install folder, so updates never touch it.

## Where speed comes from

The window never waits for Domino. Everything on screen is read from a local SQLite
database, and a background sync keeps that database current.

1. Launch: draw the list from SQLite, then sync.
2. Sync: ask for the newest page of the inbox, compare UNIDs, fetch what is missing.
3. Bodies: fetch the newest ones ahead of time, so opening a message is a local read.
4. Actions (read, flag, move, delete, send): change the local copy, queue the call, retry
   when offline, and put it back with a message if Domino refuses.
5. Search: SQLite full-text index over subject, people and body.

Targets, to be measured and not yet proven:

| Action | Target |
|---|---|
| Launch to a usable list | under 1 second |
| Open a synced message | under 50 ms |
| Search results while typing | under 50 ms |

## Stack

| Part | Choice | Why |
|---|---|---|
| Runtime | .NET 10, self-contained win-x64 | Nothing to install first |
| UI | WPF | Mail needs long virtualized lists, wrapping text and themes, which WPF has built in |
| Message body | WebView2, scripts off, no network | Mail is HTML. The runtime is already on Windows 11 |
| Local store | SQLite through Microsoft.Data.Sqlite | One file, full-text search included |
| MIME | MimeKit | Building MIME by hand is where mail apps get addresses and encodings wrong |
| Password | Windows Credential Manager | Encrypted per Windows user, and never in a file |
| Updates | Velopack and GitHub Releases | Small delta updates, no server to run |

Projects: `ACMail.Core` (API client, sync, store; no UI) and `ACMail.App`.

## Domino REST API

Mail lives under `/api/pim-v1` on the address from first launch. Sign in with
`POST /api/v1/auth`. The token is kept in memory only.

These are known to work:

- list inbox and sent, read a message, download an attachment
- mark read and unread, soft delete
- send plain mail as JSON (Base64 body)
- send attachments and replies as a draft plus a full MIME upload

These are in the published spec but **not tested yet**. Versions of the API differ, so the
app checks what the server supports instead of assuming:

| Need | Call | If it does not work |
|---|---|---|
| Newest first, in pages | `GET /inbox` with `direction`, `column`, `skip` | Pull the whole view each sync |
| Which messages are unread | `GET /messages?unread=true` | Track read state only from this app |
| Folders | `GET /labels`, `GET` and `PATCH /messages/{labelid}` | Leave folders out of version 1 |
| Drafts on the server | `GET /drafts` | Keep drafts local |
| Flags and undo delete | `PATCH /messages` with `quickFlagOn`, `softDeleteOff` | Local flags; hold deletes for a few seconds before sending them |
| Search older mail | `POST /search` with `type: FT` | Local search only |

Testing these is the first piece of work, because it decides which mockup features are real.

Problems seen in some versions of the API, to design around:

- Non-ASCII text sent as JSON arrives garbled. Test the MIME path with UTF-8 instead.
- `replyTo` does nothing. Set `In-Reply-To` and `References` in the MIME.
- Put recipients in the draft's `to`, `copyto` and `bccto` lists, never in `POST /mime`.
- The signature in Notes cannot be read. ACMail keeps its own.

## Updates

Push a `v*` tag, GitHub Actions builds and packs with Velopack,
and the app checks GitHub Releases at launch behind a small progress window.

One addition. A mail app stays open for days, so it also checks every few hours,
downloads in the background, and shows "Restart to update".

The repo is public, so the app reads releases without signing in and carries no token.

## Security

- The password goes only to the address the person entered, over HTTPS with certificate
  checks on. Redirects to another host are refused.
- The token and message content are never logged.
- The local database holds private mail. Encrypt it with a key protected by Windows
  (DPAPI), and delete it on sign-out.
- Message HTML is untrusted: sanitized, scripts off, no remote content, and links open in
  the default browser.
- Attachments are saved with the Windows "from the internet" mark, and never opened
  automatically.
- Installers are unsigned, so SmartScreen may warn on first install.

## Order of work

1. Test the untested calls above against a real server, and time them.
2. Core: first-launch setup, sign in, sync, local store.
3. Reading: list, message, search.
4. Writing: reply, new message, attachments, undo send.
5. Installer and updates.
