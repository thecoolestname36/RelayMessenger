# A channel link that gives history

Built 2026-12-25. Until then a new member of a channel was served nothing from before they joined.

## The case

Brad makes a link to a channel, sends it to Sam and closes the app. Sam opens it five minutes later, or five days later, and the
channel looks empty: Brad's location and what was written meanwhile were sent before Sam joined.

## What was decided (user, 2026-12-25)

- **The link begins the history.** Whoever joins with it is served everything since it was made, and nothing older. There is no choice
  and no switch. A choice to give away what is older was considered and left out for now.
- **The member who makes it is the proof.** The app says in the channel that it made a link. The relay has proven who sends, and that they
  are in the channel, and the server has the time: that is the stamp the link is checked against.
- **The thread shows it**, for every member: "Brad shared a link · 9:04 PM / Its history starts here", as a line across the thread. It is
  no message: no unread count, no notification, no reply or reaction, and radios never get it.
- **Making a link also sends our location**, right after the stamp, where the channel shares it and location is on. Else a member whose
  app is closed would not be on the new member's map.
- **No expiry.** Seven days were considered and left out: something that checks who joins is to take its place (see "Later").
- Where nothing is stored, a link is the channel's name and key, as before.

## How it works

1. The share dialog of a channel whose history is stored has no link yet: "Create link" makes one. Opening the dialog sends nothing.
2. The app makes an **Ed25519 key pair for this one link** (`HistoryLinkKey`). It first asks the server with it, which answers
   `unknown-link` when it can take links at all; any other answer ends it here, before the channel hears of a link.
3. It publishes a `web/1/ch/share/{channel}/{from}` with the names of the sender, sealed as everything there. The **public half** goes in
   the header `app-link`, which the relay keeps on that kind only, from a proven session only, and hands to service accounts only. So no
   member can put the link together from what they see.
4. History stores the packet like any other and notes the link and the time it was filed under.
5. The app asks again until the server knows the link (about 5 s), then shows it: `#channel=…&number=1&notify=1&history=<private half>`,
   in the fragment, which reaches no web server. If the server does not confirm it, the dialog offers "Try again" and "Share without history".
6. Whoever opens the link has the private half in the channel's saved settings (`ChannelConfig.LinkKey`) until the server has taken it.
   Before the app asks for any history it signs `relaymessenger/history-link/v1 ‖ channel id ‖ own identity key` with it and posts that
   to `POST /history/links` with its member certificate. The private half is never sent.
7. The server serves that member from the stamp on, with the line itself. A link never takes anything away from somebody who is served more already.

**Where a member's start is kept:** in `history-members.json` in Relay Services' state folder (`ChannelMembers`): public keys and relay
times, for channels whose history is approved. It was in the store's memory before, so a restart of the store made everybody a newcomer.
A channel is one there, with both its sides: who joined it is served what goes Direct and what goes on the air from the same moment.
Turning the history off deletes all of it.

## What it holds against

| Somebody | What happens |
|---|---|
| has the channel's key from a link without history, and makes a link for themselves | they are a member, so they can; it begins now, which is what they have anyway |
| changes a link, or makes up a key | `unknown-link`; they join and are served from then on |
| copies another member's signature | it names that member's key, and the token proves another one |
| sees the line in the thread | it has no key in it, and the header never reaches a web app |
| names a link again later, to move it | the first time counts |

## Known limits

- **Whoever gets the link can use it**, any number of people and at any time, as the channel's key in it.
- **A member whose app was off when the history was approved** is served from their return on. A link made before that moment by somebody
  who was there gives them the rest.
- **A link is no good once the history was turned off**, also when it is approved again.
- **500 links are remembered per channel**; the oldest gives way. Any member can make some, as fast as the relay lets them send.
- Members who were there before this was built joined anew once, at their app's first contact after the release.

## Later

The server knows every link and who uses it, so a link could be stopped, or be for one person only, without a change to its form.
