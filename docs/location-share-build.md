# Building location sharing: work packages

For the session that builds [location-share-plan.md](location-share-plan.md): one orchestrator on Opus and the Sonnet workers
it starts. The plan says **what** to build and why. This page says **who builds which part, in what order, and when it is
done**. [direct-delivery-build.md](direct-delivery-build.md) was run the same way.

- Behaviour, texts and limits: the plan decides. Where this page and the plan differ, the plan is right.
- Facts about today's code (a file, a method): the code decides. Names below were checked on 2026-12-18 (`main` just after swipe to reply);
  if one is not there, look for where it went, and report it.
- A gap or a contradiction in the plan is not a worker's to fill. The worker reports it; the orchestrator decides or asks the
  user.
- **Not before the review.** Nothing here starts until the code review of the direct-message and reaction work is done and its fixes are on
  `main` (user, 2026-12-18).

## 1. Rules that hold for everyone

Read the root `AGENTS.md` and the `AGENTS.md` of every project you touch before the first edit. These repeat the rules this
work is most likely to break.

1. **Nothing old ever reaches a radio.** A share is sent by the user's tap and by nothing else. A packet from history causes
   no publish on `msh/`. `PagedPacket_NeverTriggersAckPositionOrNodeInfoReply`, `PagedRoutingPacket_*` and every
   `RadioSafety_*` test stay as they are and stay green. Nobody edits one of them to make it pass.
2. **A share never touches the location switch.** It does not start sharing, save a preference, set our own map pin or send
   anything on a channel.
3. **`msh/` stays Meshtastic**: binary protobuf only. JSON exists only inside the sealed `web/` payload.
4. **(0, 0) and out-of-range coordinates never reach `NodeService`**, whichever way a position came.
5. **No server changes.** If a package finds it needs one, it stops and reports: the plan says there is none.
6. **The repository is public.** No secret, token, login, LAN address or machine-local setting goes into a file.
7. **Never read, search or list** `bin/`, `obj/`, `.git/`, `TestResults/`, `wwwroot/_framework/`, `.claude/worktrees/`.
8. **`dotnet` always gets an explicit `.sln` or `.csproj` and `--nologo -v normal`.** The bar is 0 warnings, 0 errors. With
   several agents building at once, each sets `UseSharedCompilation=false MSBUILDDISABLENODEREUSE=1
   DOTNET_CLI_USE_MSBUILD_SERVER=0`.
9. **The regression stack is local only and has one user at a time**: the orchestrator and G1, never a worker of waves 1 to 3.
   Every use is wrapped in `flock /tmp/claude-1000/relaymessenger-stack.lock` as `RelayMessenger.RegressionTests/AGENTS.md`
   shows. Start and stop it with its scripts only; never kill a process by a pattern.
10. **A behaviour change comes with its test**, named as behaviour (`Saving_X_KeepsY`), and each test would fail without the
    change. `RelayMessenger.Client/AGENTS.md` is D1's: each client package reports what it must now say.

## 2. Git

- **Branch `location-share`**, made from `main` when the work starts. The orchestrator creates it first.
- **Commits are allowed on `location-share` and on the workers' own branches, and nowhere else**, and only when the user's
  prompt for the build grants it; without that the project rule "no commit unless asked" holds.
- **Nobody pushes, merges into `main`, tags or deploys.** `main` gets one commit per version, named and tagged with its version; the
  user does that, or asks for it, after the final report. Intermediate commits are squashed away then, so their messages only
  have to be clear: `<package>: <what>`.
- Old branches and worktrees in this repository are the user's. Do not delete or reuse them.

## 3. How the work is run

**The orchestrator** (Opus) plans, writes the briefs, reviews, merges and verifies. It writes product code only for merge
conflicts and for the last small fixes of wave 5.

**A worker** is one Sonnet agent for one package, started by the orchestrator with its own git worktree (in Claude Code: the
Agent tool with `model: sonnet` and `isolation: worktree`). It gets a brief and returns a report. A worker that has the
`blazor-dev` skill loads it first. Workers of one wave run at the same time; a wave starts when the one before is merged and
green.

**Before each wave** the orchestrator commits `location-share`, because a worktree starts from a commit and does not see
uncommitted files. The brief names that commit.

**A brief holds**, in this order:

1. The package's id and goal in one sentence.
2. The base commit. The worker's first step is to check that it is an ancestor of its `HEAD`; if not, it resets its own
   worktree branch to it and says so.
3. What to read: the root and area `AGENTS.md`, the plan's sections named in §5, and §1 of this page.
4. The files it owns. It edits nothing else. If another file must change, it stops and reports which and why (the one
   exception is named in N1).
5. What to build and the tests that prove it.
6. How to finish: a clean build of the projects it touched, their unit tests green, one commit on its branch, no push.
7. What to report: what it built, the files changed, the test command and its last lines of output, every place where the
   plan was unclear or the code was not as described, what `RelayMessenger.Client/AGENTS.md` must now say, and anything left
   undone. A failing test is reported as failing, with the output.

**When a worker returns**, the orchestrator reads the diff before it merges:

- Does it do what the plan says, with the plan's texts?
- Is every rule of §1 kept? Look for a publish reachable from history, and for anything that switches sharing on.
- Are the tests about behaviour, and would each fail without the change?
- Did it stay in its files? Did it leave dead code or a comment that says what instead of why?

Then it merges the worker's branch into `location-share` (`git merge --no-ff`), builds the solution and runs the unit tests of
every project the wave touched. Faults go back to the same worker with the finding; a second failed round on the same point
goes to a fresh worker or is done by the orchestrator.

**Status to the user** after every wave: what is merged, what is running, percent done and the time still expected.

## 4. The waves

| Wave | Packages, side by side | Needs |
|---|---|---|
| 0 | orchestrator: branch, baseline | the review hold lifted |
| 1 | S1 Shared · P1 Pure helpers · N1 Positions from a DM · L1 One fix | 0 |
| 2 | R1 Router · M1 Map and node page · T1 Thread: reading | S1, P1, N1 for R1; N1 for M1; P1 for T1 |
| 3 | T2 Thread: share mode | R1, L1, T1 |
| 4 | G1 Regression · D1 Docs | everything merged |
| 5 | orchestrator: full run, screenshots, report | |

No two packages of one wave own the same file. `ConversationsView.razor` is T1's in wave 2 and T2's in wave 3, which is why
T2 has a wave of its own.

**Wave 0.** Create the branch. Build `RelayMessenger.sln` and run every `*.UnitTests` project: this is the baseline. If
something fails before any change, stop and tell the user.

## 5. The packages

Each names the files it **owns**, the parts of the plan it **builds**, and when it is **done**. "Plan: X" is a heading or a
bold lead-in of [location-share-plan.md](location-share-plan.md). Sizes are a rough guide: S an hour or less, M a few, L the
longest.

### S1 Shared (wave 1, S)

**Owns** `RelayMessenger.Shared/**`, `RelayMessenger.Shared.UnitTests/**`.

**Builds** (plan: On the wire, Direct DM): `WebPosition(LatitudeI, LongitudeI, PrecisionBits, Time)`; `WebText.Position`,
optional and last, left out of the JSON when null; `WebMessage.ReadText` gives null for a position out of range (latitude
beyond ±90°, longitude beyond ±180°, precision outside 1 to 32, no time), as it does for the other limits;
`RelayMessenger.Shared/AGENTS.md`.

**Done** when the exact JSON with and without a position is tested (a plain text's bytes are what they were), a text with an
unknown field or a bad position is tested, and the whole solution still builds.

### P1 Pure helpers (wave 1, S)

**Owns** in `RelayMessenger.Client/Services/`: new `LocationShare.cs`, `Mentions.cs`, `MessageTimeText.cs`, and
`ThreadGroups.cs`. In the tests: new files beside `ThreadGroupsTests.cs`, and that file.

**Builds**, with no MQTT, no storage and no UI:

- `LocationShare` (plan: On the wire, Receiving, Precision): the share text for a node; whether a text is a share by its own
  sender (exact match, the id compared as a number); the words a share shows ("Robin shared their location", "You shared your
  location"); the approximate precision for a position channel (the channel's when it is approximate, else `DefaultBits`).
- `Mentions` (plan: Receiving, Mentions): a quick "may contain" check; the parts of a text (plain runs and node mentions), by
  Android's rule (`@`, `!`, 8 hex digits, no hex digit after); the text with each known node's name in place of its token, for
  lines that are not rendered as parts (the card, a quote, Copy).
- `MessageTimeText` (plan: the date on a message): the text for a message's local time against a local now (time alone today,
  short date and time otherwise), and whether two times fall on different local days.
- `ThreadGroups.Continues`: a new day ends a group.

**Done** when each rule has its tests (the share text for several ids and near misses; mentions at the start, the end, twice,
followed by a hex digit, with an unknown node; midnight and the year boundary, written so they hold in any time zone) and the
older `ThreadGroups` tests pass.

### N1 Positions from a DM (wave 1, M)

**Owns** `RelayMessenger.Client/Services/NodeService.cs`, `Services/MapNodes.cs`. In the tests: the `NodeService*` files,
`NodeDatabaseTests.cs`, `MapPinsTests.cs` and new files.

**Builds** (plan: Receiving, Map), as state with no UI:

- A position can be recorded as one that came in a DM. Today `UpdateLocalNodeList(node, channel: null)` means "a direct
  message or an unknown source" and only fills `_nodes`. DM positions become a source of their own, newest per node.
- They are saved and loaded with the node database as the channel positions are, go when the node is removed, and follow a
  node that was renumbered.
- `GetNodesOnChannels` returns them whatever is checked, merged by `MapNodeMerge.Newest` with the channel reports, so
  `ChannelPosition` can say "from a DM" in place of a channel.
- What `GetPinChannel`, `GetPositionChannel` and `GetPositionChannels` answer today for channels, callers can now learn for a
  DM position too: where a node's newest position came from.

It keeps the solution building: where a file outside its own needs a one-line change to compile against the new shape, it
makes that change and lists it in its report. M1 does the real work there.

**Done** when tests show: a DM position is on the map's list with no channel checked; the newest report wins both ways
between a DM and a channel; it survives a reload of the node database; it goes with its node; (0, 0) never gets in.

### L1 One fix (wave 1, S)

**Owns** `RelayMessenger.Client/Services/LocationSharingService.cs`, `Interops/GeolocationInterop.cs`,
`wwwroot/js/geolocation.js`, `LocationSharingServiceTests.cs` and new test files.

**Builds** (plan: Sending, the fix; Screens, Send location): one call that gives a fix for a share: the sharing fix when
sharing is on and that fix is at most `MaxFixAge` old, else one `GetCurrentPositionAsync`. The browser is asked before
anything else is awaited (the tap's gesture). A failure comes back as the reason to show, in `LocationHelp`'s words (blocked,
unavailable, timed out, insecure page, no support). It never switches sharing on, saves nothing, sets no own pin and sends
nothing.

**Done** when tests show that sharing stays off and nothing is published, that a fresh sharing fix is reused and a stale one
is not, and each failure's reason.

### R1 Router (wave 2, M)

**Owns** in `RelayMessenger.Client/Services/`: `MessageRouterService.cs`, `MessageRouterService.Web.cs`,
`MessageRouterService.Receipts.cs`, `OutboundQueue.cs`, `Mesh/MeshPacketCodec.cs`. In the tests: the `MessageRouter*` and
`OutboundQueue*` files and a new `MessageRouterLocationTests.cs`.

**Builds** (plan: On the wire, Sending, Receiving, Radio safety):

- `OutboundKind.PositionShare`, its slot the peer: a channel broadcast and a share never replace each other; given up
  silently, as every position.
- `SendLocationAsync(peer, fix, precise)`, in the DM's mode as `SendDirectTextAsync` decides it (writing to a request
  approves it, as there). Broadcast: taking part first, then the PKI position (`PositionData` at 32 bits or
  `LocationShare`'s approximate precision; no `want_ack`, no `want_response`), then the PKI text with `want_ack`. Direct: one
  `BuildWebText` with the position. Our message shows at once, pending, as any text of ours.
- Resending a failed share sends its text again, as `ResendAsync` does for any text; the position is not sent a second time.
- Receiving: a PKI position is recorded as one that came in a DM (N1); a Direct text's `Position` is recorded the same way
  after the text is shown, only from the peer, with the checks the plan lists.

**Done** when tests show: a Broadcast share is exactly two PKI packets to the peer, the position first, with the right flags
and precision bits; a Direct share is one `web/1/text` with the position and nothing on `msh/`; the queue rule both ways;
both receiving paths, a request that waits, our own copy coming back; a paged share publishes nothing. Every older router and
queue test passes.

### M1 Map and node page (wave 2, M)

**Owns** in `RelayMessenger.Client/`: `Views/MapView.razor` and `Views/NodesView.razor` with their `.css`,
`Services/MapOverlays.cs`, `Services/AppNavigationState.cs`. In the tests: `MapOverlayBuilderTests.cs` and new files.

**Builds** (plan: Screens, A tap and Map): a DM position is a marker like any other and is drawn whatever is checked; where a
marker or the node page names the channel a position came on, a DM position says "Shared in your DM with <name>"; Show on map
works for it (`NodesView.MapTargetOf`, `MapTarget`).

**Done** when its logic is tested where it is pure, the build is clean, and the report names what it could not test without a
browser (G1 covers that).

### T1 Thread: reading (wave 2, M)

**Owns** in `RelayMessenger.Client/`: `Views/ConversationsView.razor` (everything but the composer block),
`Shared/MessageText.razor` with its `.css`, `Services/MessageLinks.cs`, `Services/ConversationService.cs`, and a new component
with its own `.css` if the share message is one. In the tests: `MessageLinksTests.cs`, `ConversationServiceTests.cs` and new
files. It does not edit `ConversationsView.razor.css` (T2's): the share message's styles go in its own component's file.

**Builds** (plan: Screens, The message, The same words elsewhere, A tap; Receiving, Mentions; the date on a message):

- The share message: one line, `bi-geo-alt`, the words, "Tap to open …"; a tap opens the node (`Nav.OpenNodeFromThread`),
  and while messages are selected it selects, as a bubble does; long press, right-click, swipe to reply, reactions and the
  status line work as on any bubble.
- Mentions in any text, in `MessageText` (which a bubble uses only when `MessageLinks.MayContain` says so: that check now
  knows mentions too).
- `MessageTime` through `MessageTimeText`, in both places that show a time.
- The conversation card's line, a reply's quote, the "Replying to" bar and Copy text use the shown words.

**Done** when the pure parts are tested (the card's line for a share, for a mention, for ours), the build is clean and the
older tests pass.

### T2 Thread: share mode (wave 3, L)

**Owns** in `RelayMessenger.Client/`: `Views/ConversationsView.razor` (the composer block and its code),
`Views/ConversationsView.razor.css`, `Services/SendStatusText.cs` (`ThreadText`), `wwwroot/js/gestures.js`, and a new pure
state helper with its tests.

**Builds** (plan: Screens, Where, Composer, Share mode, Send location; Precision):

- The placeholder and Send on an empty field, in the DMs the plan names and nowhere else.
- Share mode as the plan draws it: the same field and the same Send turning into Cancel and Send location, the details
  growing above, the two position icons following the switch, the motion and its reduced-motion form, Escape, the focus.
- Holding Send (`gestures.js`: today a long press calls `OnLongPress` for an element with `data-g`) and right-click.
- Send location: L1's fix inside the tap, busy, then `SendLocationAsync`; the red state with the reason, a new try on each
  press, Cancel.
- The states (typing, share, getting, failed) live in a small pure helper, so they have unit tests.

**Done** when the helper's tests pass, the build is clean, and it has looked at the result in a browser at phone width if it
can (else it says so: G1 and wave 5 do).

### G1 Regression (wave 4, L)

**Owns** `RelayMessenger.RegressionTests/**`.

**Builds**: in the tool (`Program.cs`), `dmwait` prints what it read of each PKI packet (the port, and for a position its
latitude, longitude and precision bits), so a script can prove that a radio reads both packets and in which order; and `dm`
can send a PKI position before its text (`--position <lat> <lon> [--precision <bits>]`), so a script can prove receiving from
the mesh. `browser/49-location-share.mjs`, section 49 of `REGRESSION.md` with how each row fails without this feature, and the project's
`AGENTS.md`. `lib.mjs` already grants and overrides geolocation (as `07-location.mjs` uses it).

Rows, at least: the placeholder, and Send on an empty field opening share mode in a DM but not in a channel; Cancel, Escape
and the typed text kept; a Direct share (one `web/1/text`, nothing reaches the radio, the other app shows the message, the
marker with no channel checked, the node page's row and Show on map); a Broadcast share (the radio reads a position then a
text; `want_ack` only on the text; 32 bits when precise, the approximate bits when not); the location switch still off and
nothing on a channel topic after a share; no fix (denied: red, the reason; granted and pressed again: sent; Cancel); a share
from the fake radio's side; a mention in a channel text showing a name and opening the node; a message from another day
showing its date.

**Done** when the script passes on the merged branch, and each row is known to fail without this feature.

### D1 Docs (wave 4, S)

**Owns** `docs/**`, `README.MD`, the root `AGENTS.md`, `RelayMessenger.Client/AGENTS.md`.

**Builds**: what the client packages reported for `RelayMessenger.Client/AGENTS.md`; the `text` row of
`docs/direct-delivery-plan.md`'s format table gains `position`; the plan's status line, and any place where the build
differed from it with the orchestrator's agreement; `docs/README.md`; `docs/architecture.md` only where a sentence became
wrong.

**Done** when nothing in the docs says what the code no longer does.

## 6. Wave 5: the orchestrator's last checks

1. `RelayMessenger.sln` builds with 0 warnings and 0 errors; every `*.UnitTests` project is green.
2. The full regression run (`scripts/run-all.sh`): the node database changed, and the root `AGENTS.md` asks for it then.
3. Screenshots at phone and desktop widths of the empty composer, share mode (precise and approximate), the red state, the
   message on both sides, the node page and the map.
4. The final report to the user: what was built, the test and regression counts, every place the build left the plan, and
   what only the user can do:
   - the check on a real radio with the Meshtastic Android app (plan: Release);
   - the commit for this version on `main`, the tag and the release (the web app alone).
