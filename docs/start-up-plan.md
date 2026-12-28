# A fast start

Built 2026-12-27. How the web app starts, what was measured, and what was tried and left out, so that it is not tried again.

## What was decided (user, 2026-12-26 and 27)

- A speed-up may only go in when **later starts** get faster too, and the download stays small.
- What is not needed for the first screen is done after it. The first screen is always the conversation list or a conversation.
- **While the app loads, the loading screen shows, never real content that does not react yet.** A saved picture of the last list was there after 0.3 s
  but could not be used before 3 s; it was rejected for that.
- A page shows an outline of itself when it is opened the first time.

## How it starts

1. `index.html` shows the loading screen; the browser fetches .NET and our code.
2. `MessageRouterService.StartAsync` reads our identity, the channels and how each person is written to, then the **saved conversation list** (`SavedList`,
   localStorage `conv_list`: title, last line, time, unread count and name chip of each conversation).
3. `MainLayout` draws the app, once, with that list. It is the real list: a tap opens a conversation. Its messages are outlined until they are read, the
   text field takes text and Send waits for them.
4. After the browser has painted it (`IScreen.PaintedAsync`): the node database, the messages, and beside them the libraries the first screen does not need
   (`LaterLibraries`: SignalR for the hub of Relay Services, the XML reader for KML files; whoever uses one waits for them first). From then on nodes and messages count, not the saved list.
5. The connection to the relay, notifications, the popups.
6. The map is built when it is opened. Nodes, Map, Settings and Connection show their outline (`Shared/PageSkeleton`) on their first opening, while .NET
   works through their code for the first time; later openings are quick, and an outline would only flicker.

A first visit, and the first start after this release, has no saved list: the loading screen then stays until the messages are read, 4 s at most.

The saved list is written two seconds after a change and when the page is hidden, and **at once when something is deleted**: it holds the last line of each
conversation, and what the user deleted must not come back for a moment at the next start. Until the messages are read nothing can be selected to delete.

## Reading what is saved

- Nodes, messages and the list come as **rows** (`SavedRows`, `js/rows.js`): the browser's own JSON parser reads them, and .NET gets one array of numbers and
  one string. Reading the node database that way takes a quarter of the time. The reader hands over the list of fields, so both sides have one order.
- The rest (identity, channels, preferences) is read as JSON by code prepared at build time (`AppJson`). It is made in "metadata" mode: the generator's
  faster writer turns a byte array that is null into `""`, and a held message of a radio then looked like one of a web user. `AppJsonTests` compares every
  saved type with what reflection writes.

## What it gives

Release build, CPU slowed four times (about a phone), 807 messages and 150 nodes, starts of both versions in turns, medians:

| | v0.4.6 | v0.4.7 (prototype) |
|---|---|---|
| Later start, list usable | 5.1 s | 2.6 s |
| The same with 4,842 messages | 5.4 s | 2.7 s |
| First visit, 10 Mbit/s | 7.6 s | 6.8 s |
| A first tap on Nodes / Map / Settings / Connection shows something | 0.32 / 0.12 / 0.13 / 0.11 s | 0.13 / 0.04 / 0.02 / 0.03 s |

An empty Blazor app takes 1.4 s in the same test: that is the floor. On the live site, in a browser with real data and the CPU slowed likewise, the list could be used
after 8.8 s with v0.4.6 and after 5.5 s with v0.4.7 (2026-12-27).

Also part of it: a conversation draws 40 messages first (was 500) and the Nodes tab 12 cards (was 50), more as their end comes near; while history streams, lists are
drawn about once a second.

## What was tried and left out

| Idea | Result |
|---|---|
| Compiling all of .NET ahead of time | A file of 29.6 MB; Cloudflare Pages takes 25 |
| Compiling only the busy parts (profile-guided) | 0.45 s off a start for 2.6 MB more download, and an undocumented setting without which the runtime crashes. Without the changes above it was more; it still would make loading 5,000 packets of history about three times faster |
| Splitting the pages into libraries of their own (RCLs), loaded on demand | Nothing for a later start, 0.13 s for a first visit; and an app left open over a release would ask for a file that is gone |
| Fetching `dotnet.native.wasm` earlier (`preload`) | The browser then drops its compiled copy: much slower |
| All .NET files in one bundle | Nothing |
| SQLite or more IndexedDB | Storage is about 4 % of a start |
| An outline for the first conversation that is opened, too | It reacted no faster and its messages came later |

## Known limits

- A conversation opened the moment the list appears shows its messages about a second later (they are being read).
- The history and notification marks on the cards come once the messages are read: they need the channels' keys.
- A conversation opened first after a start takes 0.06 s longer than before: what it needs is no longer prepared by the start.
