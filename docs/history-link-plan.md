# From when a member is served a channel, and links that give history

Links were built 2026-12-25 and released with v0.4.6. The proof behind them was replaced on 2026-12-28: the server signs a time and the
app keeps it. Before, the server kept a list of members and links (last section).

## The case

Brad makes a link to a channel, sends it to Sam and closes the app. Sam opens it five minutes later, or five days later. Without a history
link the channel looks empty: Brad's location and what was written meanwhile were sent before Sam joined.

## What was decided (user)

2026-12-25:

- **The link begins the history.** Whoever joins with it is served everything since it was made, and nothing older. There is no choice
  and no switch. A choice to give away what is older was considered and left out for now.
- **The member who makes it is the proof.** The app says in the channel that it made a link. The relay has proven who sends, and that they
  are in the channel, and the server has the time.
- **The thread shows it**, for every member: "Brad shared a link · 9:04 PM / Its history starts here", as a line across the thread. It is
  no message: no unread count, no notification, no reply or reaction, and radios never get it.
- **Making a link also sends our location**, right after it, where the channel shares it and location is on. Else a member whose
  app is closed would not be on the new member's map.
- **No expiry.** Seven days were considered and left out: something that checks who joins is to take its place (see "Later").
- Where nothing is stored, a link is the channel's name and key, as before.

2026-12-28:

- **The server does not remember who has read what, or who is in a channel.** The app keeps its own cursor and asks from there. With it the
  app shows a stamp, which the server signed: from when the link was made, or from when the history started. The server checks the stamp and
  serves nothing from before it.

## The stamp

`HistoryStamp` in `Shared`: 24 bytes, as 32 characters of base64url.

| Bytes | What |
|---|---|
| 1 | the kind: a member's own (1), or a link's (2) |
| 7 | a relay time in ms: everything after it is served |
| 16 | the server's signature (HMAC-SHA256, cut to 128 bits) over the kind, the time, the channel's id and, for a member's own, their identity key |

- The key for signing is derived from the key pair Relay Services has anyway (`relay.key`), so there is no second secret to keep.
- An app can read the time, and cannot make or change a stamp.
- The channel and the member are not in it, because whoever shows it names both and proves both, by the member certificate and the login.
- A stamp stands for a channel with both its sides: what goes Direct and what goes on the air are served from the same moment.

## How it works

**A member.** With every sync the app shows the stamps it has. The server answers with the member's own stamp for each channel: from the
earliest time that was shown and is really signed, or from now when there was none. The app keeps it with its cursors (`history_sync`), and
shows it with every page it asks for. The server serves from the later of the two, the cursor and the stamp.

**Also for a channel that is not stored.** Every member's app gets its stamp when it is first in the channel. When an admin approves the history
later, everybody who was there has all of it from the start, whether their app was on at that moment or not.

**Making a link:**

1. The share dialog of a channel whose history is stored has no link yet: "Create link" makes one. Opening the dialog sends nothing. While the
   server has not said whether it stores the channel, the dialog asks it first (3 s at most) and then says what a link does.
2. The app asks for a stamp for a word it has not said yet. A server that can sign answers `unknown-link`. Any other answer ends it here, before
   the channel hears of a link.
3. It publishes a `web/1/ch/share/{channel}/{from}` with the names of the sender, sealed as everything there. History stores it like any other packet.
4. It asks again (`POST /history/links`) with the message's id, until the server finds that word among the channel's newest packets, sent by the
   caller. The server signs the moment before it, so that the line is served with the rest, and forgets about it.
5. The link is `#channel=…&number=1&notify=1&history=<stamp>`, in the fragment, which reaches no web server. If the server does not sign, the
   dialog offers "Try again" and "Share without history".

**Opening one.** The app keeps the link's stamp with the channel (`ChannelConfig.LinkStamps`) and shows it at the next sync. The server gives a
stamp of the member's own for the same time. Up to four links wait for a server that is away, and the earliest that is really signed counts.
A link never takes anything away from somebody who is served more already.

## What the server keeps

| Kept | Why |
|---|---|
| the packets of approved conversations, sealed, in the store | they are the history |
| the admins' answers (`approvals.json`) | which conversations are stored |
| a cursor for each of the two people of a message | a message's packets are deleted once both have them |
| its own key pair (`relay.key`) | it logs in at the relay with it, and the key for stamps is made from it |
| nothing about a channel's members, their cursors or the links | the stamp says it, and only the server can have made it |

## What it holds against

| Somebody | What happens |
|---|---|
| has the channel's key from a link without history, and makes a link for themselves | they are a member, so they can; it begins now, which is what they have anyway |
| moves the time in a stamp, or makes one up | the signature does not fit: they join and are served from then on |
| shows another member's stamp | it is signed for that member's key, and the login proves another one |
| shows a stamp for another channel | it is signed for that channel |
| sees the line in the thread | there is no stamp in it: the server gives it to the one who sent the line |
| has the stamp but not the channel's key | every request needs the member certificate too |
| says that they have read less than they have | the cursor is their own business; the stamp is the limit |

Tried with the real servers in regression script 58 (HL.7 to HL.9), and in `HistoryLinkTests` and `JoinedTests` of History.

## Known limits

- **Whoever gets the link can use it**, any number of people and at any time, as the channel's key in it.
- **A stamp belongs to the device.** After a reinstall, or on a new phone, a member is served from then on, also with the same private key. The
  history link gives the rest again: the app keeps the one it joined with, for a member who pastes their key after opening it. Names come with
  a channel's history too: on a new device a chat is titled with the other person's node id until they write or announce themselves.
- **Turning the history off and on ends no stamp and no link.** What was stored before is deleted, so an old link gives what was stored since.
- **When Relay Services gets another key pair, every stamp and every link's history is void.** The links still join. Everybody starts from
  their app's next contact.
- **The release that brings the stamps does the same, once.** A link made before it joins the channel and brings no history.

## Later

Nothing on the server knows a link any more, so a single one cannot be stopped. To make one that ends, or is for one person only, a time or a key would
go into what is signed. All links and stamps of a channel would end with a number per channel that the admin raises.

## What this replaced (2026-12-25 to 2026-12-28)

Each link had an Ed25519 key pair of its own, with the public half in a header `app-link` of the share message. The server kept each member's
start and each link in `history-members.json`: up to 10,000 members and 500 links for a channel. It had these faults:

- the 10,001st member was not taken in, and was served nothing;
- a member's start survived turning the history off and on;
- a second link opened before the server had answered took the first one's place;
- an answer of 404, for whatever reason, dropped the link's key.
