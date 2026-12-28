# ACMail design

Goals, in order: fast, updates itself, easy to read and write mail in.
It started as mail only. The calendar came later, and does what the REST API does well.

## How it works for the person

- Two panes: the message list and the message. No ribbon.
- Mail that arrived since you last looked is grouped at the top as New, then today, then
  older days. Unread mail is bold wherever it is. New is not the same as unread, because
  many people leave a lot of mail unread and it would bury the list.
- Reply opens under the message, so what you are answering stays on screen.
- Send waits 10 seconds, with Undo. Mail cannot be recalled once Domino has it.
- Delete and Move happen at once, with Undo.
- Every main action has a one-letter key, shown on its button.
- Search is one box. It answers from the local copy.
- Addresses outside the company and its related companies are marked while writing.
- Pictures from the internet stay hidden until asked for.
- Follows the Windows light or dark setting.

Pictures of each screen are in [mockups](mockups).

## First launch

ACMail ships with no server in it. The first screen asks for:

1. the Domino REST API address, which must be `https`
2. the Domino user name and internet password

It signs in once to prove they work before saving anything. The address and user name go in
`%LocalAppData%\ACMail.Data\settings.json`, and the password goes in Windows Credential Manager.
The mail domain used to mark outside addresses is read from the signed-in account, and those
of related companies from the directory. They are not typed in or built in.

Signing out removes the password, the user name and the local mail, but keeps the server
address, so it is entered once per computer. "Change server" on the sign-in screen replaces it.

The data folder is separate from the install folder, so updates never touch it.

## Where speed comes from

The window never waits for Domino. Everything on screen is read from a local SQLite
database, and a background sync keeps that database current.

1. Launch: draw the list from SQLite, then sync.
2. Sync, to go easy on the server:

   | When | Request | Size |
   |---|---|---|
   | Every 30 seconds | newest 50 rows of the inbox | about 25 KB, 0.1 seconds |
   | At launch, then once an hour | the whole inbox list, to catch older mail that was deleted, moved or read elsewhere, and the folder names | about 2 MB for 3,700 messages, 1 second |
   | When mail arrives | the text of each new message | a few KB each |
   | When you open sent mail or a folder | 200 rows of that list, and more as you scroll | about 100 KB |
   | When you read a message | one request to mark it read, after it has been open for a second | tiny |
   | Every 2 hours | sign in again | tiny |

   Nothing else runs on a timer.
3. Text: the newest 200 messages are downloaded, three at a time. Older ones are downloaded
   when they are opened, then kept.
4. Actions (read, flag, move, delete): change the local copy, call Domino at once, and put
   it back with a message if that fails. A list that was asked for before an action finished
   is ignored, because it would undo the action on screen. Nothing is queued while offline yet.
5. Search: SQLite full-text index. Subject, sender and preview cover the whole inbox. Full
   text covers the messages that have been downloaded.

Measured with 3,700 messages:

| Action | Target | Now |
|---|---|---|
| Launch to a usable list | under 1 second | 1.2 to 1.6 seconds, accepted |
| Open a synced message | under 50 ms | 3 ms to read it |
| Search results while typing | under 50 ms | 3 ms to find them |

Nearly all of the launch time is .NET and WPF starting. Opening the encrypted mail and
filling the list takes about 60 ms. Compiling ahead of time (ReadyToRun) did not help.
Staying open in the notification area would make opening it feel instant.

If downloading a message marked it read on Domino, a background copy would wipe out every
unread mark. So the first sync fetches one unread message, checks it is still unread, and
only then downloads other unread mail.

## Stack

| Part | Choice | Why |
|---|---|---|
| Runtime | .NET 10, self-contained win-x64 | Nothing to install first |
| UI | WPF | Mail needs long virtualized lists, wrapping text and themes, which WPF has built in |
| Message body | WebView2, scripts off, no network | Mail is HTML. The runtime is already on Windows 11 |
| Local store | SQLite through Microsoft.Data.Sqlite, with SQLite3 Multiple Ciphers | One encrypted file, full-text search included |
| MIME | MimeKit | Building MIME by hand is where mail apps get addresses and encodings wrong |
| Password | Windows Credential Manager | Encrypted per Windows user, and never in a file |
| Updates | Velopack and GitHub Releases | Small delta updates, no server to run |

Projects: `ACMail.Core` (API client, sync, store; no UI) and `ACMail.App`.

Opening a message takes the browser out of sight at once, and back when it says that the new page
has been painted, about a fifth of a second later. Left in place it would go on showing the last
message under the new one's header.

## Domino REST API

Mail lives under `/api/pim-v1` on the address from first launch. Sign in with
`POST /api/v1/auth`. The token is kept in memory only.

These are known to work:

- list inbox and sent, read a message, download an attachment
- mark read and unread, soft delete
- send plain mail as JSON (Base64 body)
- send attachments and replies as a draft plus a full MIME upload

Tested with `tools/ApiProbe` on one real server and a mailbox of a few thousand messages.
Versions of the API differ, so the app checks what a server supports instead of assuming.

| Need | Call | Result |
|---|---|---|
| Newest first, in pages | `GET /inbox?column=$70&direction=des&count=50&skip=0` | Works, 130 to 160 ms for 50. `direction` without `column` is ignored |
| The whole inbox list | `GET /inbox?count=10000` | Works, about 1 second and 2 MB |
| Open a message | `GET /message/{unid}` | 60 to 90 ms; five at once in about 160 ms |
| Flag | `PATCH /messages` with `quickFlagOn`, `quickFlagOff` | Works, about 60 ms. A flagged message gains `FollowUpStatus` and `quickFlagStatus` |
| Delete and undo | `PATCH /messages` with `softDeleteOn`, `softDeleteOff` | Works. Undo puts the message back in the inbox |
| Drafts on the server | `GET /drafts` | Works, but can't be sorted by every column. The columns are its own: `$55` date, `$60` subject, `$66` people |
| Trash | `GET /messages/($SoftDeletions)` | Works. The columns are `$68` date, `$74` subject, `$102` sender |
| Write and send | `POST /message`, then `PUT /message/{unid}/mime?send=true` | Works in under 0.1 seconds, delivered in about 3. Accents, curly quotes and file names arrive intact |
| Change the people on a draft | `PUT /message/{unid}` | Fails, so every save or send makes a new draft and deletes the old one |
| Folder list | `GET /labels` | Works but takes 2 seconds, so only in the background. `/labels/all` took 18 seconds: never call it |
| Server search | `POST /search` | `FT` fails when the mailbox has no full-text index. `DQL` works, about 1.2 seconds |
| Unread | `GET /inbox?unread=true` | Works, no slower. Adds `@unread` to each row. The spec lists it only for `/messages`, but `/inbox` accepts it. Marking read and unread reads back correctly |
| Make a folder | `POST /label` with `DisplayName` | Works, about 0.3 seconds. A name that is taken is refused |
| Pictures in Notes mail | `GET /message/{unid}/mime` | Works. The normal call gives addresses on Domino's own website instead, so the pictures come from here, in the same order. Fetched when a message is first opened |
| Company directory | sign in with `scope: "directory"`, then `POST /api/v1/query?dataSource=directory` with `Form = 'Person'` | Works where the server offers it: 0.3 seconds and 250 KB for a few hundred people. Fetched once a day. Otherwise people from mail on this computer are suggested |
| Mail in a folder | `GET /messages/{labelid}` | Works, about 80 ms. The count matches the folder list |
| Move | `PATCH /messages/{labelid}` with `move` | Works both ways, 120 to 175 ms. To move back to the inbox, use the inbox's own id from `GET /labels` |

Not tested: whether read marks set here match the ones in the Notes client when the API runs
on a different server from the person's mail server.

What this changes:

- Server search cannot be relied on, so ACMail does not offer it and searches its local copy.
- No response carries a usable change marker, so the app cannot ask "what changed". It asks
  for the newest page often, and compares the whole list less often to catch mail that was
  deleted or moved somewhere else.

Problems seen in some versions of the API, to design around:

- Non-ASCII text sent as JSON arrives garbled. Always write the message as MIME, which is fine.
- `replyTo` does nothing. Set `In-Reply-To` and `References` in the MIME.
- Put recipients in the draft's `to`, `copyto` and `bccto` lists, never in `POST /mime`.
- The signature in Notes cannot be read. ACMail keeps its own.

## Calendar

Mail and Calendar are two sides of one window, with a switch between them in the corner of the
title bar: two icons, where the side on show is green. Each has a count that is there whichever
side is on show: unread mail in the inbox, and events left today, without those that take all day. A message being written stays as it is
while the calendar is on show.

The window draws its own title bar. The one Windows draws takes no controls, and gets lower when
the window fills the screen. Small windows laid over it were tried first: they crossed the border
and lagged behind when the window was maximized. Windows 11's choice of layouts still shows on
Maximize, because the window says that the pointer is over it.

- Day, week, month and list. The week is Monday to Friday, and a day of the weekend joins it when
  something is on it. Search takes the list's place, with what is coming up first.
- Events of the person's own can be made, changed and deleted. Meetings with guests, events that
  repeat, all-day events and those that go past midnight can only be read: the API can't say all
  that Notes knows about them, so saving one could lose something, or leave guests untold.
- Making or changing an event tells nobody. Every write says `send=false`.

What the API does that shaped this:

- The list of events can come with the time of the request in place of the time of the event, so
  the list only says which events there are. The times come from each event, read on its own when
  it is new or changed, 60 at a time with a look for mail in between.
- Times are always sent in UTC. Some versions of the REST API save other time zones an hour or
  more off without an error, so each event is read back after it is saved, and the person is told
  when the time differs.
- A new event can take some minutes to show in the list. For 10 minutes, what was changed here
  counts over what the list says.
- A new event that Domino never answered for may have been saved. ACMail says so instead of
  "Not saved", since trying again could make a second one.

Domino's list leaves out invitations nobody has answered yet, and can leave out events that
repeat. Notes shows those because it goes by the documents: whatever has a `CalendarDateTime` is on
the calendar. So the documents of the last half year are searched too:

- An invitation (`NoticeType` I) shows with a dashed line until it is answered. Its id becomes the
  id of the event once it is.
- A meeting that was moved (U) or called off (C) has a document of its own, about the first one by
  `ApptUNID`. The newest counts. For a series it is about one time of it, by `RepeatInstanceDates`.
- When the search is refused, the calendar works without these.

Last month to half a year ahead is asked for with every check for mail, and the whole calendar once
an hour. The search is more work for Domino. It runs when the inbox or the list changed, while the
calendar is on show, and otherwise every 5 minutes. What Domino says is not there goes from here as
well, instead of showing an error. An invitation in the trash can still be found by a search, so
the trash is looked at too.

It is kept in the same encrypted file as the mail.

An invitation is answered with `calendarresponse`, and Domino tells the organizer. The same call
changes an answer given before. The document is read again after that, since only that shows
whether the answer was kept: its `NoticeType` becomes A for accepted. An answer that may have been
sent is never sent again by itself. A new time for a meeting is answered by the id of its own
document, so that it can't be taken for an answer to the whole series. Answering a series is one
answer for all of its dates.

Only the organizer is told who hasn't answered, so guests see no "No reply yet" beside each other.

The app never sends anyone to Notes. What it can't do yet, it says so.

A reminder comes some minutes before an event, once for each time of it, and again if it is moved.
It is a Windows notification from ACMail itself, so it needs ACMail to be running. Unlike new mail
it also comes while ACMail is the window in use. Opening it shows the event. Events that take all
day and invitations without an answer have none.

Finding a free room and seeing other people's calendars need changes on the server, and inviting
people hasn't been tried, so these are left out.

## Writing

- Work is saved on this computer a moment after typing stops, and goes to Drafts on Domino
  when the person leaves it.
- A message waits 10 seconds before anything leaves. Closing the app sends it first.
- A send is never repeated. If the answer is lost, the person is told to check Sent, because
  sending again could deliver it twice.
- Bcc goes only in the draft's own list, never in the message.
- Quoted mail is cleaned the same way as mail being read, without its embedded pictures.
- Opening a draft made in Notes keeps its words but not its formatting. People Notes saved by
  name only can't be read back, so the person is told who to add again.

## Updates

Releases come from GitHub Actions. A `v*` tag on `main` runs the tests, packs the app with
Velopack and publishes a GitHub release. People run `ACMail-win-Setup.exe` once. It installs
for one Windows user and needs no administrator.

The app looks for a new version once it is running, then every 4 hours, and downloads it
in the background. Usually that is well under 1 MB. It goes in when the app is closed, so
nobody waits for it and the next launch is the new version. "Restart to update" does it at
once, in about 10 seconds. It is never installed at launch, where it would mean a long wait
with nothing on screen.

Closing the window usually only hides ACMail, so a version also goes in after it has been
hidden for 5 minutes with nothing being written or sent, and it comes back hidden. Each
version gets one such try, so one that won't install can't restart the app over and over.

The repo is public, so the app reads releases without signing in and carries no token. The
check runs whichever window is open, so a version that can't sign in can still be replaced.

Removing the app deletes the password, the local mail and the settings.

To try an install or update without touching the real app, build with another `AppId` and
`UpdateSource` (see `ACMail.App.csproj`).

## Security

- The password goes only to the address the person entered, over HTTPS with certificate
  checks on. Redirects to another host are refused.
- The token and message content are never logged.
- The local database holds private mail. It is encrypted with a key protected by Windows
  (DPAPI), and signing out deletes it.
- A password Domino rejects is sent once, not retried, so it cannot lock the account.
- Message HTML is untrusted. It is shown in a private-mode browser view with scripts off,
  under a policy that blocks everything but the message itself. The app answers every request
  the view makes, so nothing reaches the internet until the person asks for pictures, and
  then only pictures over https. Web links open in the default browser; other kinds do
  nothing.
- Attachments are saved with the Windows "from the internet" mark, and never opened
  automatically.
- Installers are unsigned, so SmartScreen may warn on first install.

## Names, groups and lists

- Messages are read from `rawitem/`, which has the names people were written to by. `message/`
  puts an address in place of each one, and "." for a group that has none.
- Group names and addresses come from the directory, with the people. People at related
  companies often have no record there but are members of groups, so they are taken from those.
  Groups also hold private addresses, so an address counts only when its domain matches a Notes
  organization that has members too.
- Ctrl, Shift and Ctrl+A pick several messages, and a bar over the list acts on all of them.
  Domino is sent up to 100 at a time. If one part fails, only the messages Domino hasn't
  changed are put back. Undo touches only what changed. Every delete asks first.
- Deleting a folder first moves all of its mail, by Domino's list, to the inbox. Domino would
  leave it in no folder, where ACMail never shows it. If any of it can't be moved, or the folder
  has folders inside it, the folder stays.
- PDFs, workbooks without macros, CSVs and common pictures can be opened from a message. Everything
  else is only downloaded. Before opening, the start of the file must match its name, and the copy
  is marked as from the internet and read-only. Copies are removed when ACMail starts, quits or
  signs out, and after a day.
- Rules run here, since Domino's API can't make mail rules. They work while ACMail runs, also in
  the tray, and mail that came in while it was closed is sorted at the next start.
- A rule gives each message that is new to the inbox one look. Mail that was there before, or that
  someone puts back, is left alone, and so is a message when it can't be told whether it matches.
- When several folders match, the first in the list gets the message.
- Moving inbox mail that already matches is done by the mail check, 100 messages at a time with a
  look for new mail in between. What is left is kept on disk, so it goes on after a restart.
- Unread counts for folders come from Domino every 10 minutes, and are kept current in between.
- The filter works on whole lists. The inbox is always here in full. Another folder is fetched
  in full when a filter or another order is chosen. Whether a message has files comes from the
  list until the message itself is downloaded.
- "Restart to update" is a small window that keeps its place in the title bar, since Windows
  draws the title bar and takes no buttons in it. Settings has the same button for the keyboard.

## Window sizes

`MainWindow.Layout.cs` fits the window to its width. Mockups are in `docs/mockups/sizes.png`.

| Width | Folders | List and message |
|---|---|---|
| 1080 and up | On show | Side by side |
| 620 to 1080 | On show | One place |
| 420 to 620 | In a menu | One place |

- The folder menu is a window of its own that borrows the sidebar, because the browser that
  shows messages draws over anything in the main window. For the same reason, notes such as
  "Moved to Trash" get a row of their own under a message that has the place of the list.
- In one place, the list is hidden but keeps its size, so going back finds it where it was.
- The Back button counts unread mail that came in while the list was covered.
- The borders of the sidebar and the list can be dragged, or moved with the arrow keys. The
  widths are kept with the other settings.

## Running in the system tray

- One copy runs for each data folder. Starting ACMail again brings that one forward.
- Closing the window hides it, unless that is turned off in Settings. Quit is on the icon in
  the system tray. Quitting sends anything still waiting for its undo time.
- Notifications are for unread mail that arrived since the last check, and only while ACMail
  isn't the window in use. The count on the taskbar is unread mail since it last was, not all
  unread mail: many people leave a lot of it.
- "Start when I sign in to Windows" is an entry in the person's own startup list. Removing the
  app removes it.
- Settings are in `preferences.json` beside the mail, and stay after signing out. A damaged
  file gives the usual settings, and only the listed times between checks are accepted.

## Order of work

1. Done: first-launch setup, sign in, inbox sync, encrypted local store, and a plain window
   with a list, search and message text.
2. Done: the reading screen, with formatted mail, the New group, sent mail, folders, saving
   attachments, and marking mail read or unread.
3. Done: flag, move and delete, with undo for 10 seconds (Ctrl+Z). The Flagged list holds
   flags set here, and flags set in Notes on messages whose text has been downloaded.
4. Done: writing. New messages, replies and forwards in plain text, with files, a signature,
   drafts, name suggestions from mail on this computer, and 10 seconds to undo a send. It says
   "Sent" at once; the message leaves when Undo goes away, or when the app is closed.
   Later: bold, lists and other formatting.
5. Done: logo, installer and updates.
6. Done: a calmer window, with one color for everything around the mail list, count badges,
   unread dots, red flags, a start screen and New folder.
7. Done: a refresh button, pictures inside messages, and people from the company directory.
8. Done: settings, notifications, and running by the clock.
