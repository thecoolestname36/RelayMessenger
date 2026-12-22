# Building Direct messages: work packages

For the session that builds [direct-delivery-plan.md](direct-delivery-plan.md): one orchestrator and the workers it starts.
The plan says **what** to build and why. This page says **who builds which part, in what order, and when it is done**.

- Behaviour, texts, limits and tests: the plan decides. Where this page and the plan differ, the plan is right.
- Facts about today's code (a file, a method, a line): the code decides. Names below were checked on 2026-12-16; if one
  is not there, look for where it went, and report it.
- A gap or a contradiction in the plan is not a worker's to fill. The worker reports it, the orchestrator decides or asks
  the user.

## 1. Rules that hold for everyone

Read the root `AGENTS.md` and the `AGENTS.md` of every project you touch before the first edit. These rules repeat the ones
that this work is most likely to break.

1. **Nothing old ever reaches a radio.** The relay stores nothing. Relay Services never publishes. The web app answers a
   packet from history only on `web/`, never on `msh/`. The `RadioSafety_*` tests, `ServiceAccount_CannotPublish*`,
   `RelayTopicsArePublishRefused`, `ServicesNeverPublish_*`, `TheAssembly_NeverRefersToAPublish`,
   `Hub_NeverCarriesPackets`, `WithAStore_ServicesRestarts_*`, `RadioSafety_TheStoreCannotConnectToTheRelay` and
   `PagedPacket_NeverTriggersAckPositionOrNodeInfoReply` stay as they are and stay green. Nobody edits one of them to make
   it pass.
2. **`msh/` stays Meshtastic**: binary protobuf only. JSON exists only inside the sealed `web/` payload.
3. **Crypto is managed code** (BouncyCastle). No WebCrypto. The relay never sees a key or plaintext.
4. **`web/` has its own publish method.** It takes no `msh/` topic, and the `msh/` one takes no `web/` topic.
5. **A client that breaks a rule is refused or disconnected**, with no fallback. Check the honest flows first.
6. **Nothing is kept working for the build before it.** No migration code, no compatibility switch.
7. **The repository is public.** No secret, token, login, LAN address or machine-local setting goes into a file.
8. **Never read, search or list** `bin/`, `obj/`, `.git/`, `TestResults/`, `wwwroot/_framework/`, `.claude/worktrees/`.
   The folders `RelayMessenger.Server/`, `RelayMessenger.Server.UnitTests/`, `RelayMessenger.Push/`,
   `RelayMessenger.Push.UnitTests/` and `publish/` are local leftovers, not in git and not in the solution: leave them.
9. **`dotnet` always gets an explicit `.sln` or `.csproj` and `--nologo -v normal`.** The bar is 0 warnings, 0 errors.
   With several agents building at once, each sets `UseSharedCompilation=false MSBUILDDISABLENODEREUSE=1
   DOTNET_CLI_USE_MSBUILD_SERVER=0`.
10. **The regression stack is local only and has one user at a time.** It owns fixed ports. Every use is wrapped in
    `flock /tmp/claude-1000/relaymessenger-stack.lock` as `RelayMessenger.RegressionTests/AGENTS.md` shows. Start and
    stop it with its scripts only; never kill a process by a pattern.
11. **A behaviour change comes with its test**, named as behaviour (`Saving_X_KeepsY`), and with the docs it makes wrong.
    An area `AGENTS.md` that one package alone touches is that package's. `RelayMessenger.Client/AGENTS.md` is D1's: each
    client package reports what it must now say.

## 2. Git

- **Branch `direct-delivery`**, made from `main` (at the build before Direct messages). The orchestrator creates it first. The docs
  that are uncommitted on `main` (the plan, this page, the mock pictures in `docs/images/direct-delivery/`, the line in
  `docs/README.md`) go with it and are its first commit.
- **Commits are allowed on `direct-delivery` and on the workers' own branches, and nowhere else.** The user's prompt
  grants this; without it the project rule "no commit unless asked" holds.
- **Nobody pushes, merges into `main`, tags or deploys.** `main` gets one commit per version, named and tagged
  with its version; the user does that, or asks for it, after the final report. The intermediate commits are squashed away then, so
  their messages only have to be clear: `<package>: <what>`.
- Old branches and worktrees in this repository (`worktree-agent-*`, `fixes`, `relay-services`, ...) are the user's.
  Do not delete or reuse them.

## 3. How the work is run

**The orchestrator** plans, writes the briefs, reviews, merges and verifies. It writes product code only for
`ModeCloud` (§6) and for merge conflicts.

**A worker** is one Sonnet agent, started with its own git worktree, for one package. It gets a brief and returns a
report. A worker that has the `blazor-dev` skill loads it first. Workers of one wave run at the same time; a wave
starts when the one before is merged and green.

**Before each wave** the orchestrator commits `direct-delivery`, because a worktree starts from a commit and does not see
uncommitted files. The brief names that commit.

**A brief holds**, in this order:

1. The package's id and goal in one sentence.
2. The base commit. The worker's first step is to check that it is an ancestor of its `HEAD`; if not, it resets its own
   worktree branch to it and says so.
3. What to read: the root and area `AGENTS.md`, the sections of the plan named in §5, §1 and §7 of this page.
4. The files it owns. It edits nothing else. If another file must change, it stops and reports which and why.
5. What to build and the tests that prove it (from §5 and the plan's "Tests").
6. How to finish: clean build of the projects it touched, their unit tests green, one commit on its branch, no push.
7. What to report: what it built, the files changed, the test command and its last lines of output, every place where
   the plan was unclear or the code was not as described, and anything left undone. A failing test is reported as
   failing, with the output.

**When a worker returns**, the orchestrator reads the diff before it merges, against this list:

- Does it do what the plan says, with the plan's texts and limits?
- Is every rule of §1 kept? Look for a publish on `msh/` reachable from history, and for any publish in Services.
- Are the tests about behaviour, and would each fail without the change?
- Did it stay in its files? Did it leave dead code, a compatibility shim or a comment that says what instead of why?

Then it merges the worker's branch into `direct-delivery` (`git merge --no-ff`), builds the solution and runs the unit
tests of every project the wave touched. Faults go back to the same worker with the finding; a second failed round on
the same point goes to a fresh worker or is done by the orchestrator.

**Status to the user** after every wave: what is merged, what is running, percent done and the time still expected.

## 4. The waves

| Wave | Packages, side by side | Needs |
|---|---|---|
| 0 | orchestrator: branch, baseline | |
| 1 | S1 Shared contract | 0 |
| 2 | R1 Relay · C1 Client transport · C2 Client state and rules | S1 |
| 3 | H1 History and Push · C3 Client messages | R1 for H1; C1 and C2 for C3 |
| 4 | U1 Thread UI · U2 Settings and link UI | C3, and the orchestrator's `ModeCloud` (§6) |
| 5 | G1 Regression · D1 Docs | everything merged |
| 6 | orchestrator: final checks, report | |

**Wave 0.** Create the branch and commit the docs. Build `RelayMessenger.sln` and run every `*.UnitTests` project: this
is the baseline. If something fails before any change, stop and tell the user.

## 5. The packages

Each names the files it **owns**, the parts of the plan it **builds**, and when it is **done**. "Plan: X" is a heading
or a bold lead-in of [direct-delivery-plan.md](direct-delivery-plan.md).

### S1 Shared contract (wave 1)

**Owns** `RelayMessenger.Shared/**`, `RelayMessenger.Shared.UnitTests/**`.

**Builds** (plan: Topics, Message format, the `nextBeforeMs` paragraph of Relay Services):

- `Services/WebTopic`: the one place that knows `web/1/{kind}/{to}/{from}`. Build and strict parse (64 lower-case hex
  digits, a known kind, `to` ≠ `from`, nothing after), the kinds `text`, `mode`, `ack`, the two client filters, the two
  service filters, and the node numbers of both keys (`MeshNodeNumber.FromPublicKey`).
- `Services/WebMessage`: seal and open as the plan's format says; reading the version and the id without a key (Services
  needs only those); the content records for `text` and `mode` with their JSON (unknown fields ignored); the limits of
  §7 as constants.
- `RelayProtocol`: the CONNACK names `web-dm`, `web-rate-interval-ms`, `web-rate-burst`, beside `rate-interval-ms`.
- `HistoryPageResponse`: `NextBeforeMs`, as an optional last value, so that nothing else has to change in this wave.
- `RelayMessenger.Shared/AGENTS.md`.

**Done** when the plan's Shared tests and a table of good and bad topics pass, and the whole solution still builds.

### R1 Relay (wave 2)

**Owns** `RelayMessenger.Server.Relay/**`, `RelayMessenger.Server.Relay.UnitTests/**`.

**Builds** (plan: Relay, Who can reach a Direct topic): the `web/` rules in `TopicAcl` for each kind of session; the
stamp; the 16 KB limit; the `web/` budget as its own counter (`RateLimit:WebDirect`, `appsettings.json`,
`appsettings.schema.json`); the CONNACK values; the PUBACK reason. Uses `WebTopic` for every check: no second parser.

Known from the code: a refused subscription already closes the connection; MQTTnet refuses `$share/`;
`InterceptingOutboundPacketAsync` is where a PUBACK can be changed; `RelayGuards` writes the CONNACK properties.

**Done** when the plan's Relay tests pass, `RadioSafety_AWebTopic_NeverReachesARadio` among them, every older relay test
passes unchanged, and `RelayMessenger.Server.Relay/AGENTS.md` says what the relay now does with `web/`.

If the regression stack's relay needs a setting to allow this (its start scripts are not R1's files), R1 reports it for
G1.

### C1 Client transport (wave 2)

**Owns** in `RelayMessenger.Client/`: `Services/MqttService.cs` (with `IMqttService`), `Services/OutboundQueue.cs`,
`Services/MeshDelivery.cs`, `Options/MqttOptions.cs`. In the tests: `MqttService_*Tests.cs`, `OutboundQueueTests.cs`
and new files beside them.

**Builds** (plan: Connecting, Sending, the Radio safety bullet):

- The CONNACK's `web-dm` and `web/` budget, readable through `IMqttService`, with whether Direct works on this connection.
- The two `web/` filters, made from the key this connect proved, subscribed only after `web-dm` = `1`, and never kept in
  the set that is applied again on every connect.
- With `web-dm` = `0`: connect again, three times at most, then stay.
- A `web/` message is handed on by its own event, with its topic, payload and relay time. It never goes to
  `RawMessageReceived`.
- A publish method for `web/` only, and `PublishAsync` refusing `web/`.
- `MeshDelivery` gains the relay's `relay-src` and `relay-key` of a live packet (optional last values). The app does not
  read them today.
- The outbound queue's second lane: `web/` publishes paced by the `web/` budget, a text before a `mode`, otherwise as
  today (the same bytes on a retry, sent on the PUBACK, given up as today).

**Done** when these plan tests pass: no Direct publish without `web-dm` = `1`; three reconnects at most; the old key's
filter is not subscribed after a change of key; lane order; the two budgets do not wait for each other. Every older
`MqttService_*` and `OutboundQueue` test passes.

### C2 Client state and rules (wave 2)

**Owns** in `RelayMessenger.Client/`: `Services/NodeService.cs`, `Services/MeshIdentityService.cs`, a new folder
`Services/Direct/`, `Program.cs`. In the tests: the `NodeService*`, `NodeDatabaseTests` and `MeshIdentityService` tests
and new files.

**Builds** (plan: State, "seen on the web app", the receiving table, The user turns the switch, Requests, Link and QR
code), as state and pure rules with no MQTT and no UI:

- `NodeService`: `WebSinceMs` per node, with one call for "heard live as `web-proven` with this key" and one for "seen by
  a Direct message or a link". Earliest wins. Cleared when the key on record changes. Saved with the node.
- `Direct/DeliveryModeService`: the entry per own node and peer (`Off`, `OnSinceMs`, request waiting, the token of an
  opened link) in localStorage, `SinceMs`, "is this DM Direct", "is the switch locked", turning it on and off, deleting
  with the conversation.
- `Direct/DeliveryRules`: the receiving table as one pure function. In: what arrived (kind, `web/` or `msh/`, relay time,
  from the peer or from an own device) and the DM's state. Out: show or ignore, whether the person is now seen, whether a
  `mode` is owed. Every cell of the table is one test.
- `Direct/MessageRequests`: when a first text is a request, the newest 20 texts, the 50 waiting requests, what Approve and
  Deny change. Pure; the messages themselves stay where they are today.
- `Direct/ContactLink`: build and read `#dm=<payload>&t=<token>` (`SharedContact` from the Meshtastic NuGet, base64url),
  the node-number check, the 2,048 limit, own link, key mismatch. And taking a read link in: record the key and names
  when there are none, mark the person as seen, keep the token, and answer with the peer to open or the reason it was
  refused. The three places that open a link (the address, "Join link", a link in a message) only call this.
- `MeshIdentityService`: this device's link token, made on first use, replaced by "New link".

**Done** when each rule above has its tests from the plan's Client list, and the older tests pass.

### H1 History and Push (wave 3)

**Owns** `RelayMessenger.Server.Services.History/**`, `...Services.History.Storage/**`, `...Services.Push/**`,
`...Services.Common/**`, `RelayMessenger.Server.Services/**`, and all their `*.UnitTests` projects. Not the store.

**Builds** (plan: Relay Services): History's two new filters and filing by the keys in the topic; the page's key check for
`web/` packets; `nextBeforeMs`; Push's filter and its alert rules for a Direct text. `nextBeforeMs` comes from what the
one read of the store returned, before the key check: the repository interface and the store's wire record do not
change.

Known from the code: `IRelayPacketHandler.TopicFilters` is where a module names its filters; `RelayPacket.Key` is the
relay's `relay-key`; `ServicesPrincipal.GetIdentityKey` is the token's key; `KeyedConversationId.Direct` is the DM's
conversation id; `Alerts.DirectAsync` holds today's rules for a DM.

**Done** when the plan's Services tests pass, the composed host works end to end against the real relay with R1 in it
(`RelayMessenger.Server.Services.UnitTests`), the store's tests pass with the store's code unchanged, and the History and
Push `AGENTS.md` files are right.

### C3 Client messages (wave 3)

**Owns** in `RelayMessenger.Client/`: `Services/MessageRouterService.cs`, `Services/ConversationService.cs`,
`Services/MessageArchive.cs`, `Services/MessageTombstones.cs`, `Services/History/**`,
`Services/RelayServices/RelayServicesClient.cs`, `wwwroot/js/messageStore.js`, `Program.cs`. In the tests:
`MessageRouter*Tests.cs`, `HistorySync*Tests.cs`, `HoleBookTests.cs`, `ConversationServiceTests.cs`,
`SavedMessagesTests.cs` and new files.

**Builds** (plan: Receiving, The user's other devices, What the app sends by itself, Sending, First contact, Requests,
the token; and "Packets left out must not stop the device"). This package joins C1 and C2 to the messages:

- The `web/` handler beside `HandleRawAsync`: open, decide with `DeliveryRules`, show, save. A `web/` packet from a
  history page takes the same handler. A kind the app does not handle, `ack` included, is dropped unopened.
- `msh/` direct texts pass through the same decision, so an ignored one is not shown and not acknowledged.
- The `mode` it owes: at once, ids gathered up to 50, not for a text older than 7 days, not while a request waits, not a
  second time for an id another own device reported.
- Marking "Not received", and Resend: a new id, the same bubble, the old id tombstoned.
- Sending a Direct text through C1's lane, with the token while one is owed; no NodeInfo first.
- `ChatMessage` and `StoredMessage` gain the mode and "not received"; a saved message without them is Broadcast.
- Requests: a first text makes one, Approve and Deny, eviction (as Deny). The mesh acknowledgment of a Broadcast text is
  sent as today.
- The node's `WebSinceMs` is fed from live packets (C1's `relay-src` and `relay-key`) and from Direct messages.
- `HistorySync` follows `nextBeforeMs`, also after an empty page, and moves the hole's top there.

**Done** when the rest of the plan's Client tests pass (all but the ones about what is drawn), with
`PagedPacket_NeverTriggersAckPositionOrNodeInfoReply` unchanged and a new test that a packet from history publishes
nothing on `msh/`.

### U1 Thread UI (wave 4)

**Owns** in `RelayMessenger.Client/`: `Views/ConversationsView.razor` and its `.css`, `Services/SendStatusText.cs`,
`Shared/MessageText.razor` and its `.css`, `Services/MessageLinks.cs`, `wwwroot/css/app.css`. Tests beside them.

**Builds** (plan: UI, the parts "On your own messages", Composer, Requests, DM header; the contact link in a message and
in "Join link"): the status line with `ModeCloud`, its words, `data-mode` and the status dialog; the composer's
placeholder and length limit; the request thread (two pills, the line in the composer's place); the header without its
lock and with the mode on the settings pill.

Pictures: `images/direct-delivery/mock-messages-1.png`, `mock-messages-2.png`, `mock-requests-and-contact.png`.

### U2 Settings and link UI (wave 4)

**Owns** in `RelayMessenger.Client/`: `Views/Settings/DirectSettings.razor`, `Views/Settings/UserSettings.razor`, a new
`Shared/ContactShareDialog.razor` with its `.css`, `Pages/Index.razor`, `wwwroot/css/prefs.css`. Tests beside them.

**Builds** (plan: UI, the parts "DM settings page" and "Settings, User"; Link and QR code, Sharing and Opening): the
Delivery section with its switch, the two clouds and the three texts; the line when Direct cannot work on this
connection; "Share my contact" with QR (`QrSvg`), link, Copy, Share and "New link"; opening a contact link from the
address.

Pictures: `images/direct-delivery/mock-settings.png`, `mock-requests-and-contact.png`.

**Both UI packages**: use the app's own classes before new ones (`pref-page-btn`, `pref-switch`, `app-modal`, `share-qr`,
`share-link`, `conv-status-btn`); a style both need and only one owns is reported, not copied. Follow the app's UI
rules in `RelayMessenger.Client/AGENTS.md`. Real buttons, `aria-label` on icon-only ones, the switch as `role="switch"`.
The pictures show the look; the plan's texts are the ones to use.

**Done** when the plan's tests about what is drawn pass. Looking at it is the orchestrator's, once both are merged: it
starts the stack inside the lock, takes screenshots of a DM thread, a request, the DM settings page in its three states
and the share dialog, at phone and at desktop width, compares them with the pictures and sends differences back.

### G1 Regression (wave 5)

**Owns** `RelayMessenger.RegressionTests/**`.

**Builds** (plan: Tests, Regression run):

- The new rows in `REGRESSION.md` and their script, placed in a group in `scripts/run-all.sh`. A third web client and
  the counts "what a radio received" and "what another web client received" may need new tool commands (`Program.cs`).
- **The older scripts first.** Two things change under them: a DM between two browsers is now Direct, and a first DM
  to a browser is a request that must be approved before the browser can answer. Find every script that sends or opens a
  DM (`33-dm-ack`, `38-notifications`, `25-history-sync`, `12-saved-messages`, `03-radio` and others), run it, and change
  the script only where the new behaviour is the plan's. A failure that the plan does not explain is a finding.

**Done** when every new row passes, would fail on `main`, and the changed older scripts pass. G1 does not do the full
run; the orchestrator does (§6).

### D1 Docs (wave 5)

**Owns** `docs/**`, the root `AGENTS.md`, `README.MD`, `RelayMessenger.Client/AGENTS.md`, and any other area
`AGENTS.md` a package left wrong.

**Builds** (plan: Order of work, step 7): `architecture.md`, `login-flow.md`, the root `AGENTS.md` (the overview, the
guardrails that say `msh/` only or "never answers", the new `RadioSafety_*` test in the list),
`relay-services-plan.md` and `history-sync-plan.md` where the page's answer is described. In `docs/README.md` the plan
moves from "Plans" to "Design records", and its status line says built. In the plan itself D1 changes that line and
nothing else; where the code ended up different from the plan, D1 lists it for the orchestrator.

**The main `README.MD` is part of this package, not an afterthought.** It is what a visitor and an operator read. Every
place where Direct messages make it wrong or incomplete, at least:

- **Goal and Architecture**: direct messages between two web apps travel on `web/`, to those two only; the relay now
  carries `msh/` and `web/`; what Relay Services sees of them.
- **Key Technical Notes**: the Direct format beside the PKI one, in a line or two, with a link to the plan.
- **Traffic quick reference**: the `web/` path in the text and in the figure (`docs/images/mqtt-flows.svg`): web client to
  relay to the other web client, and no path to a radio. Under "Radio safety", "the web client never republishes ...
  never answered" becomes what is true now: it answers history only on `web/`, which no radio can subscribe to, and the
  new `RadioSafety_AWebTopic_NeverReachesARadio` joins the tests named there.
- **Message history** and **Notifications**: a Direct message is kept and alerted as the DM it belongs to; an alert goes
  only to the recipient's key.
- **Configuration**: under Relay, the row for `RateLimit:WebDirect:PermitsPerSecond` / `Burst` (`1` / `3`); under Relay
  Services, that `History:MaxPackets` now also counts packets of up to 16 KB.
- **What a user can do**, where the README lists it: the Direct switch per DM, "Share my contact" (link and QR code),
  approving or denying a first message.
- **More documentation**: the plan as a design record.

The README keeps its voice and length: a few sentences per point, details by link. Its phone picture
(`docs/images/showcase.png`) is made again by the orchestrator (§6); D1 changes the picture's alt text if what it shows
changed. A changed figure is looked at, rendered, before it is called done.

## 6. What the orchestrator does itself

**`ModeCloud`, before wave 4.** Both UI packages need it, so neither owns it. `RelayMessenger.Client/Shared/ModeCloud.razor`:
one parameter for the mode, one for the size. It draws the font's filled cloud and cuts the mark out of it.

```html
<!-- viewBox 0 0 16 16; the cloud is the path of bi-cloud-fill -->
<path fill="currentColor" d="M4.406 3.342A5.53 5.53 0 0 1 8 2c2.69 0 4.923 2 5.166 4.579C14.758 6.804 16 8.137 16 9.773 16 11.569 14.502 13 12.687 13H3.781C1.708 13 0 11.366 0 9.318c0-1.763 1.266-3.223 2.942-3.593.143-.863.698-1.723 1.464-2.383"/>

<!-- Direct: two arrows. Stroke .95, round caps and joins, no fill -->
<path d="M5.7 7.7h4.6M9.2 6.6l1.1 1.1-1.1 1.1M10.3 10.5H5.7M6.8 9.4l-1.1 1.1 1.1 1.1"/>

<!-- Broadcast: a dot between two pairs of arcs. Dot r .95; arcs stroke .95, round caps, no fill -->
<circle cx="8" cy="9.2" r=".95"/>
<path d="M6.5 7.7a2.3 2.3 0 0 0 0 3M9.5 7.7a2.3 2.3 0 0 1 0 3M4.9 6.6a4.2 4.2 0 0 0 0 5.2M11.1 6.6a4.2 4.2 0 0 1 0 5.2"/>
```

- The marks are holes: what is behind the icon shows through (the green bubble, the page). Cut them with an SVG mask
  whose definitions stand once in the page, as `Shared/ConnLightDefs.razor` does for its gradients. The pictures were
  drawn with the marks in the background's colour, which looks the same.
- Sizes in the pictures: 16 px beside the 12 px status words, 24 px beside the switch, 17 px in the line under it.
- It is decoration (`aria-hidden`); the name "Sent Direct" or "Sent as Broadcast" is on the element around it.
- The user tuned these shapes by eye: the two marks have the same stroke and the same weight in the cloud. Do not
  redraw them.

**The final checks, wave 6**, in this order:

1. `dotnet build RelayMessenger.sln --nologo -v normal`: 0 warnings, 0 errors.
2. Every `*.UnitTests` project green. The tests named in rule 1 of §1 are present, unchanged and green.
3. Search the diff of `direct-delivery` against `main`: no publish on `msh/` reachable from a history packet; no
   publish at all in `RelayMessenger.Server.Services*`; no secret or address; no leftover `TODO`, shim or `ack` handling.
4. The full regression run, `RelayMessenger.RegressionTests/scripts/run-all.sh`, inside the lock (about 18 minutes; do
   not build or edit while it runs). A failure is looked into before it is called flaky.
5. The README: its phone picture made again with `RelayMessenger.RegressionTests/showcase/make-showcase.sh`, inside the
   lock, and a read of `README.MD` from top to bottom against the built app. Every point of D1's list is there, nothing
   in it still describes the build before, and the traffic figure renders and shows `web/`.
6. A read of the whole diff as a pull request: correctness first, then consistency with the plan and dead code.

Then the report to the user, and stop:

- what was built, by package, and what differs from the plan and why;
- what changed in `README.MD`, section by section;
- the test numbers: unit tests per project, regression rows passed and failed;
- what is not done or not verified, plainly;
- what the user has to do: review, squash onto `main` as one commit, tag, and release in the plan's order (relay first, then
  Relay Services and the web app; the store is not released).

## 7. Numbers and names, in one place

| What | Value |
|---|---|
| Topic | `web/1/{kind}/{to}/{from}`, keys as 64 lower-case hex digits |
| Kinds the relay accepts | `text`, `mode`, `ack` |
| Kinds the app handles | `text`, `mode` (`ack` is dropped) |
| Payload | `version 1 ‖ id u32 LE ‖ nonce 13 ‖ ciphertext ‖ tag 16`, at most 16 KB (16,384 bytes) |
| Key and cipher | X25519, HKDF-SHA256 with `relaymessenger/web-dm/v1`, AES-256-CCM, AAD = topic ‖ version ‖ id |
| Text | at most 2,000 bytes UTF-8 on `web/`; 200 on `msh/`, as today |
| Ids in one `mode` | at most 50 |
| No answer to a text older than | 7 days |
| `web/` budget | 1 a second, burst 3, own counter (`RateLimit:WebDirect`) |
| CONNACK | `web-dm` = `1` or `0`; `web-rate-interval-ms`; `web-rate-burst` |
| Reconnects for an unproven key | 3 at most |
| A request keeps | the newest 20 texts |
| Requests that wait | 50 at most; a newer one takes the oldest one's place |
| Link | `https://<host>/#dm=<SharedContact, base64url>&t=<token>`, at most 2,048 characters |
| Token | 16 random bytes per device |
| Names in code | `DeliveryMode` (not "Direct", which means a DM), `MessageRequest` (not "Request", which is Access's) |

## 8. Not in this build

Leave these out, also when they look close: delivery receipts (sending or acting on an `ack`), groups, a block list,
reading Meshtastic's own contact links, a limit by bytes in the store, any change to the store's code, any change to
channels.
