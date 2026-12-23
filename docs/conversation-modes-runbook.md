# Conversation modes: the run book for background workers

Status: **built**, 2026-12-23; section 7 is the record of the run, 7.6 its result. The spec is
[conversation-modes-plan.md](conversation-modes-plan.md) ("the plan"), sections 2 to 9, and
[approvals-contract.md](approvals-contract.md) ("the contract"). This page says how to build them with background workers: phases,
gates, one lane for each worker, and what each lane owns. It follows the run of [no-server-keys-plan.md](no-server-keys-plan.md),
which worked.

## 1. What done means

The run is done when all of these hold on the merged code. Phase 4 checks each one.

| # | Goal | Shown by |
|---|---|---|
| 1 | Nothing goes on `msh/` unless the user chose Broadcast there | the tests of lanes C1 and C2, `ADirectChannel_PublishesNothingOnMsh` |
| 2 | Every channel starts Direct and works between web apps on `web/` | lane C1's tests, lane G2's rows |
| 3 | Each member chooses how they send, a message goes one way, and every member reads both | lanes C1 and C2 |
| 4 | Where Relay Services is registered, no web app's packet passes on `msh/` without an approval, also while it is down. Radios always pass | the relay's tests (contract, section 9), lane H's `EndToEndTests` |
| 5 | Broadcast, notifications and history are approved one by one, for a channel or a conversation. Approved users are gone | lanes A, S and P, the sweep of Phase 4 |
| 6 | Relay Services holds no stored history | `NoServicesAssembly_HoldsStoredHistory` |
| 7 | Notifications work without history and without a store | Push's tests, `ModuleRuleTests` |
| 8 | One list of conversations, and screens as in the mock | lane C4, screenshots in Phase 4 |
| 9 | Radio safety and "no key on a server" hold | every guard named in the root `AGENTS.md`, and the new ones (the plan, section 13) |

## 2. The spec, and which lane builds which part

- **Frozen for the run:** the plan's sections 2 to 9 with the names and numbers of its section 11.4, and the whole contract.
- **The record:** the plan's sections 10 to 12. Read them for reasons, not for rules. Where they differ from sections 2 to 9, those
  sections count, and the worker says so in its report.
- **A spec that is wrong, unclear or silent** stops a worker: it reports and does not decide. The orchestrator settles a name or a
  number, in the sense of the plan's section 11.4, and writes it into section 7 here. What changes what a user sees, or what a
  server passes, stores or alerts, goes to the user as a new question in the plan (62 is next).

| The plan | Built by |
|---|---|
| 4.1 the app's own rule, 4.7 names and keys | C2 |
| 4.2 Direct and Broadcast in a channel | C1 (the setup, Direct, the choice), C2 (its approval) |
| 4.3 a message between two people | R and A (the question), C2 |
| 4.4 the rule, 4.6 radios | R, A |
| 4.5 a refused Broadcast | R (the reason), C2 (what the message shows, Resend) |
| 4.8 pins | C5 |
| 5.1 to 5.4 multicast, keys, topics, the relay | Phase 0, R, C1 |
| 5.5 Relay Services and the store | S, P, A |
| 5.6 the web app | C1 |
| 6 approvals | Phase 0, A, S, P, C3 |
| 7 history in the store | S |
| 8 notifications | P, C3 |
| 9 screens | C4; Connection's pages in C3, the map in C5 |
| The contract, A: the question | R asks, A answers |
| The contract, B: the approvals | A, C3 |
| 13 guards | each lane its own; those across servers in H |

Every answer of the plan's section 11.2 is in one of these sections. Three need nothing built: 25 (no permits), 34 (no budget for a
channel) and 35 (the relay remembers no answer).

## 3. The run book (the orchestrator)

### 3.1 Before starting

- **The user's go-ahead** (2026-12-23): the run, with background workers on Opus 5.6 and Sonnet 5.6, and worktrees as needed.
  Worktrees are cut from a commit, so the contract and each lane are committed on local work branches, `wip/modes` and
  `wip/modes-<lane>`. Nothing is committed on `main` or on `conversation-modes`, nothing is pushed, tagged or released, and the
  result is handed over staged and uncommitted.
- **Not given:** pictures of the mock in the repo. The canvas is private and the repo is public, so they stay outside it (Phase 0,
  step 3).
- **Models:** the orchestrator is an Opus 5.6 session. Every worker is started with the Agent tool, in the background, with
  `isolation: "worktree"` and the model of its lane (section 5): `model: "opus"` is Opus 5.6, `model: "sonnet"` is Sonnet 5.6. At
  most six workers run at once.
- **A worktree starts at the tip of `main`**, not at the commit it is to build on (seen 2026-12-21). A worker's first command moves
  it: `git switch -C wip/modes-<lane> <commit>`, then `git log --oneline -1`, and it stops if the commit is not the one in its brief.
- **Read first:** the root `AGENTS.md`, every area `AGENTS.md`, `docs/architecture.md`, the plan and the contract in full,
  `RelayMessenger.RegressionTests/AGENTS.md`.
- **Commands:** always an explicit `.csproj` or `.sln` and `--nologo -v normal`. Never read `bin/`, `obj/`, `.git/`,
  `TestResults/` or `wwwroot/_framework/`. One build at a time in one worktree.
- **A fresh worktree has no git-ignored file.** Checked 2026-12-21: outside build output these are the client's
  `appsettings.Local.json` and `appsettings.Production.json`, and no unit test needs them. Check it again in Phase 0.
- **A worker that runs out of room** stops at a state that builds, commits, and reports what is left. The orchestrator starts a fresh
  worker on the same branch with that report. A lane is never left half done on a branch that does not build.
- **Progress:** at every gate tell the user the phase, the percent done and the time left. Weights: Phase 0 15, Phase 1 35, Phase
  2 20, Phase 3 10, Phase 4 20.

### 3.2 Phases

```
Phase 0  baseline, proofs, the contract     the orchestrator alone
Phase 1  R  A  S  P  G1  C1                 six lanes side by side
Phase 2  H  C2  C3                          H once R, A, S and P are merged; C2 and C3 once C1 is merged
Phase 3  C4  C5                             once C2 and C3 are merged
Phase 4  G2, the regression run, D, checks, sweep, review, hand-over
```

The client is the long pole: C1, then C2 with C3, then C4 with C5. A lane is done when section 3.4 holds; then it is merged into
`wip/modes`. Lanes that run side by side own different paths, so a conflict means that a lane left its paths: send it back.

**Phase 0: baseline, proofs, the contract** (no workers)

1. `git switch -c wip/modes` from `conversation-modes`, which is at `main`'s tip with these pages not yet committed. Commit the
   three pages and the line in `docs/README.md`, each by its name: never `git add -A`.
2. **Baseline.** A clean build of `RelayMessenger.sln` and every `*.UnitTests` project, one by one. Write the passed count of each
   into section 7. A count may drop later only because a feature went.
3. **The mock.** Its screens are pictures in `~/relaymessenger-mock/`, 390 px wide and named as on the canvas, with a `README.txt`
   that lists them and the notes of the canvas (made 2026-12-23). Give lanes C3 to C5 the folder's full path. Add no picture to
   the repo.
4. **Proofs**, each on a throw-away copy, with controls that show the test can fail (the plan, section 12, "To prove first", 1 to 4).
   Write each result into section 7 and remove the copy.
   - A wait in the relay's publish hook holds up that one client and nobody else.
   - The reason of a refusal reaches the web app in the PUBACK, through the browser's WebSocket, in a Release build.
   - A SUBSCRIBE with user properties works from the web app in a Release build.
   - The derivations of the plan's section 5.2 agree with a second implementation.

   **If one fails, stop and tell the user.** The design rests on them.
5. **The contract**, section 4 below. Commit.
6. **Gate:** `RelayMessenger.Shared`, `RelayMessenger.Shared.UnitTests` and `RelayMessenger.Server.Services.Common` build with 0
   warnings, and the tests of `Shared.UnitTests` pass. The rest of the solution does not build now. That is expected: each lane
   repairs its own projects.

**Phases 1 to 3.** Start each lane from the newest commit of `wip/modes` with the brief of section 3.3 and its lane of section 5.

- **After C1**, before C2 and C3 start: the orchestrator adds the one file that C2 and C3 share, and commits it.

  ```csharp
  // RelayMessenger.Client/Services/Approvals/IApprovalStates.cs
  public enum ApprovalState { None, Pending, Approved, Denied, Unknown }   // Unknown: Relay Services has not answered
  public interface IApprovalStates
  {
      ApprovalState Get(string what, ConversationKey conversation);        // what: one of ApprovalKinds
      int? NumberOf(ConversationKey channel);                              // of its Broadcast approval; null without one
      // number: the one the user selected, for a channel's Broadcast
      Task AskAsync(string what, ConversationKey conversation, int? number = null, CancellationToken ct = default);
      event Action? Changed;
  }
  ```

  C3 writes the class behind it. C2 uses it, and mocks it in its tests.
- **After a lane stops using a name of section 6, "Left standing"**, the orchestrator deletes it from `Shared` and builds.
- **Gate of each phase:** every project a merged lane owns builds with 0 warnings, and its tests pass.

**Phase 4: prove and hand over**

1. `dotnet build RelayMessenger.sln --nologo -v normal`: 0 warnings, 0 errors. Every `*.UnitTests` project, one by one, against the
   baseline.
2. Start lane G2: the scripts and the checklist, written against the merged app.
3. **The regression run**, as its `AGENTS.md` says (`scripts/run-all.sh`), in the main checkout switched to `wip/modes`, one stack
   at a time, and no build while it runs. This is the first time the new scripts run, so expect the longest loop of the run here: a
   failing script goes back to lane G2 or to the lane whose code is wrong. A test written against an old build is no product
   failure: run it again.
4. **Real firmware** (the plan, section 12, 5): `meshtasticd` started with a config file whose LoRa module is `sim`, not with `-s`.
   On a channel nobody approved, two radios talk through the relay; a radio's message reaches the web user; the answer is refused
   until an admin approves the conversation.
5. **Look at it:** screenshots at phone and desktop width of every screen of the mock, beside its picture.
6. **Check the goals** of section 1, one by one.
7. Start lane D (docs) on the merged code.
8. **Sweep** (section 6): outside `docs/` a search of the repository finds none of the names under "Gone at the end". Then, for
   every type and member a lane removed, search for what only it called. A public member that nobody calls raises no warning.
9. Review the whole diff as a pull request: correctness first, then dead code. Fix, and repeat steps 1 and 3.
10. `git switch conversation-modes && git merge --squash wip/modes`. Leave it staged. Report to the user: what was built, every test
    count beside the baseline, anything skipped or failing, and the release order of the plan's section 13. **Do not commit, push,
    tag or release.**
11. After the user's commit, and with their yes: remove the lanes' worktrees and delete the local work branches.

### 3.3 The brief every worker gets

Paste this, then the worker's lane from section 5, then the commit to start from.

> You are one worker on RelayMessenger, on the change "conversation modes". First: `git switch -C wip/modes-<lane> <commit>`, then
> check `git log --oneline -1`. Read `AGENTS.md`, the `AGENTS.md` of every project you touch, `docs/conversation-modes-plan.md`
> sections 2 to 9, `docs/approvals-contract.md`, and your lane in `docs/conversation-modes-runbook.md`.
> - Build exactly what those say. They are frozen: if something is wrong, unclear or missing, stop and report it. Do not decide it
>   yourself, and do not change `RelayMessenger.Shared`, `DirectChannelKeys.cs` or the contract files in `Common` (run book,
>   section 4).
> - Change only the paths your lane owns. What you need elsewhere goes into your report.
> - The solution does not build as a whole. Build and test only your own projects, each by its `.csproj`, with `--nologo -v normal`.
>   Never start the regression stack: its ports are shared.
> - Adapt existing tests. Delete one only when what it tests is gone. Every new rule gets a test that fails without it.
> - When you remove something, remove what only it used: helpers, constants, texts, options, test support. Leave no unused code, no
>   commented-out code and nothing "kept for compatibility". Write nothing that reads old saved state.
> - Radio safety comes first: nothing stored, and nothing an app has received, may ever reach `msh/`. The guards named in `AGENTS.md` stay
>   as they are unless your lane says otherwise.
> - Leave every `AGENTS.md` and everything under `docs/` alone: lane D writes them from the merged code.
> - Never read `bin/`, `obj/`, `.git/`, `TestResults/` or `wwwroot/_framework/`. Commit to your own branch only. Never push.
> - If you run out of room: stop at a state that builds, commit, and report what is left.
> - Done means 0 warnings, 0 errors, and all your test projects pass. Report: the files you changed, the tests you added, the exact
>   commands you ran with their passed and failed counts, and what you did not do, in plain words.

### 3.4 Accepting a lane

Do not take a worker's word. In its worktree:

1. run its build and its tests yourself;
2. `git diff --stat` against its starting commit shows only its own paths;
3. search its paths for the names its lane says are gone;
4. read the new code against the spec, the parts on radio safety and on who may do what first.

Send it back with the exact failure, or merge.

## 4. Phase 0: the contract in code

The orchestrator makes this, with its tests, and then nobody but the orchestrator changes it.

**`RelayMessenger.Shared`**

| File | Change |
|---|---|
| `Services/WebTopic.cs` | the six-level form with a scope; the kinds of each scope (the plan, section 5.3); one service filter for a scope and kind; the app's filters for `dm` and `ch`. The kind `mode` and the four fixed filters leave the lists |
| `Services/WebMessage.cs` | `MaxPayloadLength` becomes `MeshTopic.MaxPayloadLength`, `MaxTextBytes` 200. Sealing and opening with a channel's 32-byte key beside the key pair of two people. Content records: what a channel carries, with the sender's names, a position, a pin. `nodeinfo` carries Meshtastic's `User` message as bytes, not JSON, and an empty one is the question |
| `Services/DirectChannel.cs`, new | the public half only: the labels of the plan's section 5.2, checking a member certificate against a channel's public key, the form of `member-proof` |
| `Services/KeyedConversationId.cs`, `ConversationId.cs` | the third form `dc:{64 hex}`. `IsDirect` becomes `IsMessage`: a Direct channel is no message |
| `Services/MembershipRule.cs` | a member of `dc:` is who shows its certificate. The Broadcast side of a channel with no key takes any proven key. `ServicesErrors.Keyless` goes |
| `Services/AppHeaders.cs`, `ChannelSignature.cs` | the four headers stay. `app-chan` is the channel id of the plan's section 5.2, and `app-sig` is checked with it |
| the routes, records and JSON of `Services/` | the approvals of the contract's section 4, with `ApprovalKinds`, a channel's number in the request and the status of its Broadcast approval, and the errors `side-taken` (it names the side that is taken) and `name-taken` |
| beside `RelayProtocol.cs`, outside `Services/` | the question of the contract's section 3: its route and two records. The sender is a public key |
| `RelayProtocol.cs` | `broadcast-approval`, `web-channels`, `member-proof`, and the PUBACK property `broadcast` with `not-approved` and `unchecked` |

**`RelayMessenger.Client/Services/Mesh/DirectChannelKeys.cs`**, new, linked into `Shared.UnitTests` as `ChannelSigner.cs` is: a
channel's secret from its name and key, the signing key, the sealing key, the member certificate, the text signature.

**`RelayMessenger.Server.Services.Common`**: `IApprovals` (is this approved for that conversation?) and `IApprovalRule` (may it be,
and it was taken back) beside `ITrustedUsers`. `IKeptConversations`, `TrustLevel.Approved` and the policy `ServicesAuth.Approved`
go. The library still builds.

**Tests**, in `RelayMessenger.Shared.UnitTests`:

- pinned vectors for the secret, both keys, a certificate and a text signature: a 16-byte PSK, a 32-byte PSK, the default key, no
  key. Two names on one PSK give two channels;
- a certificate for another member, another channel or another label fails; one made for a channel's Broadcast side
  (`ChannelSigner`) is worth nothing here, and the other way round;
- topics: each scope and kind round-trips; five levels, an unknown scope, an unknown kind and a wildcard in a key's place do not
  parse; a filter of one scope never matches a topic of the other;
- a message sealed for one topic does not open under another, and one sealed with a channel's key does not open with a pair's;
- ids: `dc:` round-trips and its longest form fits the limit; membership of all three forms;
- `NoContract_CarriesAKey` covers the new records.

Remove the tests of what was removed. Write the pinned public keys into section 7, for lane G1.

## 5. Lanes

| Lane | Phase | Model | Owns | Builds |
|---|---|---|---|---|
| R relay | 1 | opus | `RelayMessenger.Server.Relay/**`, `RelayMessenger.Server.Relay.UnitTests/**` | those two |
| A access | 1 | opus | `RelayMessenger.Server.Services.Access/**`, `...Access.UnitTests/**`, `...Services.Common/**` but the contract files, `...Common.UnitTests/**` | those, each alone |
| S history and store | 1 | opus | `RelayMessenger.Server.Services.History/**`, `...History.Storage/**`, `...History.UnitTests/**`, `RelayMessenger.Server.Store/**`, `...Store.UnitTests/**` | those, each alone |
| P push | 1 | sonnet | `RelayMessenger.Server.Services.Push/**`, `...Push.UnitTests/**` | those two |
| G1 regression: the tool | 1 | sonnet | `RelayMessenger.RegressionTests/**` but `browser/[0-9]*.mjs` and `REGRESSION.md` | the tool only |
| C1 the app's channels | 1 | opus | `RelayMessenger.Client/**`, `RelayMessenger.Client.UnitTests/**` | those two |
| H host and guards | 2 | sonnet | `RelayMessenger.Server.Services/**`, `RelayMessenger.Server.Services.UnitTests/**`, the guards in `Common.UnitTests` | the servers |
| C2 the rule in the app | 2 | opus | the client, but what C3 owns | the client |
| C3 approvals, history, notifications | 2 | sonnet | in the client: Relay Services (its list below) | the client |
| C4 screens | 3 | sonnet | the client, but what C5 owns | the client |
| C5 location | 3 | sonnet | in the client: map, positions, pins (its list below) | the client |
| G2 regression: the scripts | 4 | sonnet | `RelayMessenger.RegressionTests/browser/**`, `REGRESSION.md` | none |
| D docs | 4 | sonnet | every `AGENTS.md`, `docs/**` (of the three pages of this change only the status line), `README.MD`, the settings schemas' texts | none |

Opus has the lanes where a wrong judgement breaks radio safety or lets somebody in. Sonnet has the lanes with a narrow rule and
tests that catch a slip.

### Lane R: the relay

- **Do:** the contract's sections 2 and 3, the relay's half, and the plan's section 5.4.
  - `TopicAcl` takes scopes and kinds from `WebTopic`. `dm` is today's rule with the scope. `ch`: a subscription needs a
    `member-proof` for the session's own proven key, and a publish needs the channel to be held. A service account gets one filter
    for each scope and kind.
  - Limits: `MaxWebSubscriptions` 16 becomes 64; at most 256 certificate checks for a connection, then it is closed; the CONNACK
    says `web-channels` = 50.
  - The publish hook has to wait for an answer now. Its order is the contract's section 2.2. Today
    `ForwardedWebPackets.TryAdd` looks a packet up and remembers it in one step: split it, so that a packet is remembered only once
    it is passed on.
  - `IBroadcastApproval` in `Broker/`. Its caller over HTTP in `Approval/`, registered only when `Approval:Url` is set, with
    `Approval:Key`: 2 s, at most 64 questions open, and anything but a 200 with `allowed` is no answer. It is the only code in the
    relay that calls another server. The question names the sender of a sealed message by the public key its session proved, never
    by a node number. A packet on a channel's topic is asked about by its channel alone.
  - At start: `Approval:Url` set means the rule holds, whatever answers. A `RelayAuth:Services` login without `Approval:Url` gets a
    warning. A question without an answer is logged, but not once for each packet.
  - The CONNACK property `broadcast-approval`, and the PUBACK property `broadcast`.
  - The relay's `appsettings.schema.json` learns `Approval`.
- **Tests:** the contract's section 9, "The relay alone", "The relay, with a fake Relay Services" and "For a radio". The cases of
  the plan's section 12, "Tried", as real tests. `RadioSafety_ADirectChannel_NeverReachesARadio`.
  `TheRelay_CallsAnotherServerOnlyToAsk`, by assembly metadata.
- **Must still pass, untouched:** all of `RadioSafetyTests`, `ServiceAccount_CannotPublish*`, `RelayTopicsArePublishRefused`,
  `AppHeaderTests`.
- If you add a helper to `TestRelay.cs`, say so in your report: lane H has a copy of that file.

### Lane A: Access, and the rest of `Common`

- **Do:** the contract's section 3, Relay Services' half, and section 4; the plan's section 6.
  - Requests in memory (100 open, 10 of one person). An admin's answers saved in `approvals.json`, yes and no. Status, withdraw,
    `end`, and the admin's list, approve, deny and take back. The hub tells the asker and the watchers.
  - An admin's own request is approved at once: that is how a channel is approved in advance. A message is never approved without a
    request of one of its two people.
  - A channel with no key is approved as any other, for all three. Its Broadcast side is named with the empty key and has no proof.
  - A channel's request for Broadcast carries its number, 0 to 7, selected by whoever asks. The approval keeps it; status, the
    admin's list and the hub tell it. Two channels may have the same one, and a request without one is refused.
  - A Direct side has one Broadcast side (`side-taken`).
  - `IApprovalRule` is asked before a yes and told when an approval is taken back or ended. `IApprovals` is answered here, for
    History and Push.
  - The question: `POST /internal/v1/broadcast/check`. The shared key only, no identity token, no request with an `Origin`, and no
    route without a key. Answered from the saved approvals alone: a channel by its name and hash, a sealed message by the sender's
    proven key and the node number of the other key. A packet on a channel's topic is answered by its channel alone, also when it
    goes to one node.
  - Approved users go: the request to become one and its list, approving and revoking a user, the approved list in `access.json`,
    and with it the file. A node number is bound to a key only for an admin.
- **Tests:** the contract's section 9, "Access". `TheQuestion_IsAnsweredWithoutTheRelay`.
- **Gone when done:** `access.json`, and every name with `Approved` that means a user.

### Lane S: History, its storage and the store

- **Do:** the plan's sections 7, 5.5 (History and the store) and 6; the contract's section 9, "History".
  - `MemoryHistoryRepository` moves from `History.Storage` into `RelayMessenger.Server.Store`. The library keeps the contract, the
    wire and `RemoteHistoryRepository`.
  - Without `Store:Url` History registers what a switched-off History registers today. `History:MaxPackets` leaves `HistoryOptions`.
  - Keeps and leases go: `JsonKeepStore`, `KeepSnapshot`, `KeptConversations`, `LeasesController`, the keeps of
    `HistoryAdminController`, `history.json`. What is stored is what `IApprovals` calls approved for history.
  - `IApprovalRule`: no to a second key on one channel bucket (`name-taken`), and to everything while there is no store. Taken
    back or ended: what was stored is deleted at once.
  - Ingest reads `web/1/dm/…` and `web/1/ch/…`, every kind, when the relay's `relay-key` is the topic's `from`. A channel's packets
    go under `dc:{channel}`. `HistoryIngest.TryReadWeb` names today's four kinds: it takes them from `WebTopic` now.
  - A member's joined time for each side of a channel, kept in the store (the plan, section 7). A page never holds a packet from
    before the caller's.
  - A channel with no key is stored as any other: `HistoryFailures.Keyless` goes. Only an envelope in the `encrypted` form is
    stored, as today, and never an open (`decoded`) one.
  - When the store is full, packets of web sessions whose key is not proven go first. Today that is "not approved".
  - The store parses `dc:` buckets, and its wire carries the joined times.
  - History's tests run against the store, in process (`HistoryFixture`, `StoreOutageTests`).
- **Tests:** the contract's "History". `TheStore_CallsNoOtherServer`, by assembly metadata. `NoServicesAssembly_HoldsStoredHistory`
  is lane H's.
- **Must still pass:** `RadioSafety_TheStoreCannotConnectToTheRelay`, the repository contract.

### Lane P: Push

- **Do:** the plan's sections 8 and 5.5 (Push); the contract's section 9, "Push".
  - `IApprovals`, asked for `notifications`, in place of `IKeptConversations`: three uses in `Alerts.cs`, three in
    `SubscriptionService.cs`.
  - A text on `web/1/dm/text/…` alerts as `web/1/text/…` does today. A text on `web/1/ch/text/…` alerts every subscription of
    `dc:{channel}` but the sender's. No other kind alerts.
  - A channel text on `msh/` alerts as today, by its signature. `app-chan` is the channel id now, so the text alerts the
    subscriptions of `dc:{app-chan}`. A `PKI` text stays as it is.
  - The rule "a public-key channel alerts only from approved users, and only them" goes, in `Alerts.cs` and
    `SubscriptionService.cs`. `PublicChannelKeys` itself stays in `Shared`.
  - A channel's alert names the channel id and nothing else.
  - A channel is registered by its Direct side, so `PushFailure.Keyless` goes.
- **Must still pass:** `NoServerAssembly_OpensAMessage`; no reference from Push to anything of History.

### Lanes G1 and G2: the regression run

- **G1, the tool** (Phase 1): `Program.cs`, `WebCommands.cs`, `ServicesClient.cs`, `WebSession.cs` and `browser/lib.mjs`: the new
  topics, `dc:` ids checked against the pinned keys of section 7, a member certificate, asking for and giving an approval as an
  admin. Helpers in `lib.mjs` that put a channel on Broadcast and that approve as an admin.
- **G1, two kinds of stack** in `scripts/`: the default one with a relay alone beside Relay Services and the store, and one whose
  relay has Relay Services registered (`Approval:Url`), for the new group.
- **G2, the scripts** (Phase 4), written against the merged app, with the controls as lanes C1 to C5 made them.
- **Old scripts:** a channel a script uses with radios is put on Broadcast first. Where a script kept history or turned
  notifications on, an admin approves it first. Rows that tested leases, keeps or approved users go, and `14-channel-order.mjs`
  tests numbers instead of dragging.
- **New rows**, in the scripts and in `REGRESSION.md`:
  - a new user's default channel is Direct, and two web apps talk in it with no radio hearing them;
  - a link and a QR code give another app name and key, and the number if the channel has one, and it reads both what is sent
    Direct and what is sent on Broadcast;
  - joining with a taken number adds the channel without a question; a name that is there with another key asks, and Cancel
    changes nothing;
  - a new channel has no number; choosing Broadcast asks for one and offers the first free; approved, the channel has it, the same
    in a second member's app, also where that app has another channel with it; taken back, the number is gone;
  - "Announce node" reaches the web members of a channel where the user sends Direct, and the radios of one where they send on
    Broadcast;
  - choosing Broadcast: the text reaches a radio and the web members, and nothing of it goes on `web/`;
  - on the registered stack: not approved, a text reaches web apps only and the radio nothing; approved, the next one reaches the
    radio; taken back, the next one does not; Relay Services stopped, "Broadcast failed, sent Direct", and Resend after it is back;
  - a radio writes to a web user: shown, the text field closed, no acknowledgment until an admin approves;
  - history from the moment of joining only; either person ends a message's history;
  - a notification with history ("New message") and without ("New activity"); one alert for a Broadcast text;
  - a waypoint sent to two places;
  - an unencrypted channel, approved: its history and its notifications work, and a second user who only knows its name loads the
    history.
- **Neither lane runs the scripts.** G1 builds the tool. G2 reports its scripts as written, not run: the orchestrator runs them.

### The client lanes

For each of them: a control that stays keeps its `data-testid`, and a new one gets one. The regression scripts find controls by them.

### Lane C1: the app's channels

Alone in the client. It ends with an app in which every channel starts Direct and can be put on Broadcast, on a relay alone. Two steps
in one worktree, each ending with a client that builds and passes.

- **First, today's app on the new contract:** `IsMessage`, the `dm` scope in `MessageRouterService.Web.cs` and `MqttService.cs`, and
  `app-chan` and `app-sig` from the new keys (`MeshPacketCodec.cs`, `SendingHeadersTests`). Nothing a user does changes yet.
- **Then Direct channels:** the plan's sections 4.2, 5.1 to 5.3 and 5.6.
  - `ChannelConfig` gains its number and how this member sends. Every channel starts Direct: a made one, a joined one, the default
    one. The 65 uses of `ChannelService` stay, but for those that take the place in the list for the number (`ChannelList`,
    `ConversationsView`, `PositionChannelPicker`, `ChannelEditor`, `BroadcastIndex`). A number is 0 to 7 or none, and a new
    channel has none. In this lane, as on a relay alone: the number its link carries, else the one the member selects when they
    choose Broadcast. That step offers the first free one on the device. Lane C2 takes it from the approval where there is Relay
    Services. Two channels may share one; the lowest is primary; without a number a channel is Direct only.
  - Joining (`ChannelLink.cs`, `ChannelService.JoinAsync`, `ChannelJoinDialog.razor`): the number from the link, nothing
    overwritten for a number, and the prompt of the plan's section 4.2 only for a name that is there with another key. Dragging
    the list goes (`reorder.js` and what only it used): nobody sets a number by hand.
  - **One gate for `msh/`:** the one place every publish on it passes refuses a channel that is on Direct or has no number. There
    is no exception for a packet to one node.
  - Subscribing to each channel with its `member-proof`. A channel can be written to once its SUBACK is in.
  - `text` and `react` on `web/1/ch/…`, sealed with the channel's key, with the sender's long and short name. Receiving as the
    plan's section 5.6 says. A newer sealed name replaces an older one, and a NodeInfo wins over both.
  - A message goes one way, by the mode. One text limit, 200 bytes.
  - The app's own link and QR code get `&number=`, and the share dialog a Meshtastic link for radios.
  - Only the switch this needs. Lane C4 makes the screens.
  - **Tests keep their meaning:** give the fixtures a helper that puts a channel on Broadcast, and use it where a test is about `msh/`.
- **Tests:** `ADirectChannel_PublishesNothingOnMsh`, over every kind the app can send; `AMessage_GoesOneWay_ByItsChannelsMode`;
  `AMember_ReadsBothWays_WhicheverModeTheyChose`; `TwoNamesOnOneKey_AreTwoChannels`; `AChannelWithoutANumber_OnlySendsDirect`;
  `Joining_TakesTheNumberFromTheLink`; `TwoChannelsWithOneNumber_AreBothRead_AndSendApart`;
  `ANameWithAnotherKey_IsReplaced_OnlyAfterAYes`; `AMeshtasticSet_TakesItsNumbersFromItsOrder`;
  `NothingSent_CarriesAPrivateKeyOrPsk` also searches for the secret and the private keys of the plan's section 5.2.
- **Must still pass, untouched:** `PagedPacket_NeverTriggersAckPositionOrNodeInfoReply`,
  `PagedRoutingPacket_WithOrWithoutWantAck_PublishesNothingAtAll`, the codec's byte-level tests.
- **Gone when done:** dragging the channel list (`reorder.js` and what only it used), and a text limit that depends on the mode.

### Lane C2: the rule in the app

Side by side with C3. It ends with an app that broadcasts only where its user chose to and, on a registered relay, only when approved.

- **Owns:** everything in the client and its tests that C3 does not own. Its work is in `MessageRouterService*.cs`, `MqttService.cs`,
  `OutboundQueue.cs`, `MeshIdentityService.cs`, `ChannelService.cs`, `Services/Direct/**`, `Services/Mesh/**` and `SendStatusText.cs`.
- **Do:** the plan's sections 4.1, 4.3 to 4.5 and 4.7.
  - The CONNACK's `broadcast-approval`, and the PUBACK's `broadcast` in what a refused publish reports (`MqttService.cs`).
  - Sending on Broadcast needs both: the user's choice there and, on a registered relay, `IApprovalStates` saying approved. That
    holds for what the user writes and for what the app answers by itself.
  - A message between two people: the mode is kept with the conversation and never changes by itself; what arrives is shown
    whichever way it came. The `mode` notice and the rule that drops a text (`DeliveryRules`) go.
  - With a radio: no acknowledgment and no answer before the approval. Before a first message the NodeInfo goes in an approved
    channel the radio was heard on, where the user sends on Broadcast, if it has not gone out there. Without such a channel the
    composer says what is missing and nothing is sent. The NodeInfo after a radio's "unknown key" answer follows the same rule.
  - A refusal the relay states: a channel text goes on `web/` under the same id and shows "Broadcast failed, sent Direct", a
    message falls back or is "Not sent". Resend sends it on `msh/`, without `app-kind`. A packet the relay never confirmed is
    tried again as today.
  - NodeInfo: before the first Broadcast in a channel, no repeats, nothing on saving a name or a key; asking an unknown sender on
    the way that reaches them (`nodeinfo` on `web/`, a NodeInfo on `msh/`). "Announce node" announces in every channel the user can
    send in, by the way they send there: `nodeinfo` on `web/`, a NodeInfo on `msh/`.
  - Where there is Relay Services the request for Broadcast carries the number the user selected, and a channel's number is what
    its approval says (`IApprovalStates.NumberOf`): set when the channel is approved, whatever else has that number here, and gone
    when the approval is taken back.
  - A channel link no longer turns "Enable Position Requests" on (`ChannelService.ApplyOffer`).
- **Tests:** the contract's section 9, "Web app". `NothingGoesOnMsh_WithoutTheUsersChoice`, over every kind the app can send;
  `ApprovedIsNotEnough_WithoutTheChoice`; `AnApprovedChannel_TakesTheNumberOfItsApproval_AlsoATakenOne`;
  `ATakenBackApproval_TakesTheNumberAway`; `AnnounceNode_GoesToEveryChannel_ByItsMode`;
  `ARadiosMessage_IsShown_AndNotAcknowledged_BeforeAnApproval`; `ANodeInfoToOneRadio_NeverGoesOnAChannelWithoutANumber`;
  `AnAnnounce_IsNotRepeated`; `AnUnknownWebSender_IsAskedOnWeb_ARadioOnMsh`.
- **Gone when done:** the client's last use of `WebTopic.Mode`; the periodic announce; the announce on saving.

### Lane C3: approvals, history and notifications in the app

Side by side with C2.

- **Owns:** `Services/Approvals/**` but the interface; `Services/RelayServices/**`, `Services/History/**`, `Services/Notifications/**`,
  `RelayHistoryService.cs`, `HistoryNotice.cs`, `HistoryChoiceService.cs`, `HistorySyncText.cs`, `NotificationService.cs`,
  `NotificationAskService.cs`, `NotificationText.cs`, `PushClient.cs`, `ConversationIds.cs`, `ServicesStatusText.cs`,
  `Views/ConnectionView.razor`, `Views/HistorySection.razor`, `Views/NotificationsSection.razor`, `Shared/HistoryControls.razor`,
  `Shared/NotificationRow.razor`, `Shared/NotificationAsk.razor`, `wwwroot/service-worker.js`, `wwwroot/js/notifications.js`;
  their tests.
- **Do:** the contract's section 4 from the app's side; the plan's sections 6, 7 and 8.
  - The class behind `IApprovalStates`: asking, the status of every conversation with a channel's number, the hub's news. A
    channel's request names every side it has (`ConversationIds`).
  - History and notifications ask for an approval where they added a lease or a keep. Turning notifications on no longer keeps
    history. Either person can end a message's history.
  - `HistorySync` shows its certificate as soon as history is approved. Change how it names conversations, not how it tracks holes:
    it is the most delicate code in the app.
  - A channel with no key has working switches, as any channel: `NotificationText.IsKeyless` and its reason go, the warning stays.
  - The service worker says "New message" when this device loads that chat's history and "New activity" when not, and finds a
    channel's name on the device.
  - Connection: "Approvals" in place of "Access". A user's requests; an admin's inbox, what is approved, "Pre-approve a channel",
    and the line that says when the relay does not ask.
- **Tests:** `ARequest_NamesEverySideOfAChannel`; `TurningNotificationsOn_KeepsNoHistory`;
  `TheNotificationsWords_FollowTheDevice`; `WithoutRelayServices_NothingAboutApprovalShows`.
- **Gone when done:** `CanLease`, every lease and keep in the client, the request to become an approved user.

### Lane C4: screens

Side by side with C5. Build to the pictures in `~/relaymessenger-mock/` and to the plan's section 9. Where the two differ, the
plan counts.

- **Owns:** everything in the client and its tests that C5 does not own. Its work is in `Views/ConversationsView.razor`,
  `Views/Settings/**`, `Views/NodesView.razor`, `Shared/**`, `Pages/Index.razor` and `wwwroot/css/**`. It leaves Connection's pages
  as C3 made them.
- **Do:** the one list with its cards, marks and header frame; Add and "Join link"; a channel's settings in each of its states, as
  a user and as an admin; a message's settings; the Channels page with each channel's mode; the thread: the mark on each text, the
  status line with its details and Resend, the line above the text field when radios write where the user sends Direct, the closed
  text field of a conversation with a radio that is not approved. "Direct messages" become "Messages" in the 18 lines that show
  it.
- **Tests:** the view tests there are, adapted. `ACard_MarksOnlyWhatIsOn`; `ChannelsWithoutAMessage_StandAtTheEnd_ByName`;
  `AnAdmin_SeesApproveWhereAUserSeesAsk`.

### Lane C5: location

Side by side with C4.

- **Owns:** `MessageRouterService.Positions.cs`, `MessageRouterService.Waypoints.cs`, `LocationSharingService.cs`, `Position*.cs`,
  `Location*.cs`, `Map*.cs`, `WaypointChannels.cs`, `Views/MapView.razor`, `Views/WaypointEditor.razor`,
  `Views/Settings/PositionSettings.razor`, `Views/Settings/PositionPrecisionEditor.razor`, `Shared/PositionChannelPicker.razor`,
  `Shared/Location*.razor`, `Interops/*Map*`, `wwwroot/js/meshMap.js`, `wwwroot/js/miniMap.js`; their tests. It may add the two
  cases for `pos` and `pin` where `MessageRouterService.Web.cs` hands an arriving kind on, and nothing else in that file.
- **Do:** the plan's sections 4.8 and 5.3. A live position in a Direct channel goes on `web/` only, by today's rules. A pin goes to
  every place the user ticked, by the way they send there, under one id, and is locked to its maker when that is more than one
  place.
- **Tests:** `APositionInADirectChannel_NeverGoesOnMsh`; `APin_GoesToEveryTickedPlace_ByItsOwnRule_UnderOneId`;
  `AConversationWithARadioThatIsNotApproved_CannotBeTicked`.

### Lane H: the composed host and the guards

- **Do:** the host and its settings schema (no `History:MaxPackets`), `ServicesStack`, `HostTests`, `EndToEndTests`. `TestRelay.cs`
  here is a copy of the relay tests' file: bring over what lane R added.
- **Add, end to end with the real relay and the store:** the contract's section 9, "Together".
- **Add the guards**, by assembly metadata, beside the ones there are: `NoServicesAssembly_HoldsStoredHistory`;
  `NoServerAssembly_OpensAMessage` learns the seal with a channel's key.
- **Must still pass:** `ServicesNeverPublish_NotInCode_AndNotWhileServingHistory`, `TheAssembly_NeverRefersToAPublish`,
  `Hub_NeverCarriesPackets`, `WithAStore_ServicesRestarts_*`, `ModuleRuleTests`.

### Lane D: docs

Describe what is built, from the merged code, not from the plan.

- Root `AGENTS.md`: the overview of the relay, Relay Services, the store and the client; the radio-safety list with the new guards;
  the release order; the `meshtasticd` notes (a radio without the recipient's key refuses to send, and `-s` switches sealing off).
- Every area `AGENTS.md`, `docs/architecture.md`, `docs/README.md` (these pages are built), `README.MD`, the settings schemas' texts.
- Point `docs/direct-delivery-plan.md` ("Topics", "Groups"), `docs/relay-services-plan.md` (also its section 0, on channels with
  no key) and `docs/store-plan.md` to the plan where it replaces them.
- Set the status line of the three pages of this change to built, with the date. Leave the rest of them as the record.

## 6. Dead after this change

**Left standing by Phase 0**, because the client still compiles against it. The orchestrator deletes each from `Shared` once the
lane named has stopped using it.

| What | Last user |
|---|---|
| `WebTopic.Mode` and the content of a `mode` notice | C2 |
| the routes and records of leases, keeps and the request to become an approved user | C3 |

**Gone at the end.** Outside `docs/`, a search of the repository finds none of these. A guard or a test that asserts one of them is
absent is fine.

| What | Where | Removed by |
|---|---|---|
| `IKeptConversations`, `TrustLevel.Approved`, `ServicesAuth.Approved` | `Common` | Phase 0 |
| `web/1/{kind}/…` with five levels, `ServiceTextFilter` and its three siblings | `Shared` | Phase 0 |
| the approved users: their request, list, approval and revocation; `access.json` | Access | A |
| `JsonKeepStore`, `KeepSnapshot`, `KeptConversations`, `LeasesController`, the admin's keeps, `history.json`, `History:MaxPackets` | History, the host's schema | S, H |
| `MemoryHistoryRepository` in the shared storage library | `History.Storage` | S |
| the kept-only rule and the trusted-only rule of alerts | Push | P |
| `WebTopic.Mode`, the `mode` notice, the dropped text and "Not received" of `DeliveryRules`, the switch to Direct by itself | `Shared`, the web app | C2, then Phase 3's start |
| the periodic NodeInfo, the announce on saving a name or a key | the web app | C2 |
| `CanLease`, `AddLeaseAsync`, leases and keeps on every screen, "Access" on the Connection page | the web app | C3 |
| dragging the channel list to set the numbers (`reorder.js`) | the web app | C1 |
| sections in the conversation list; "Direct messages" as a title | the web app | C4 |
| the 2,000-byte text limit and a limit that depends on the mode (`TextLimit`) | `Shared`, the web app | Phase 0, C1 |
| the routes and records of leases, keeps and the request to become an approved user | `Shared` | Phase 3's start |
| `ServicesErrors.Keyless`, `HistoryFailures.Keyless`, `PushFailure.Keyless`, `NotificationText.IsKeyless`, and the switched-off rows of a channel with no key | `Shared`, History, Push, the web app | Phase 0, S, P, C3 |
| rows on leases, keeps and approved users | the regression run | G2 |

By hand, at the release: the plan's section 13.

## 7. Record

Filled in by the orchestrator during the run. Its own choices are marked as not the user's.

### 7.1 Where the run stands

| Phase | State |
|---|---|
| 0 | **done**, 2026-12-23: baseline, four proofs, the contract |
| 1 | from `236c191`. Merged: **P** (142 tests, baseline 132), **G1** (builds; nothing of it has run against a stack yet), **S** (store 127, baseline 104; history 174, baseline 158), **C1** (client 1960, baseline 1919). **A** (Access 96, baseline 35; Common 73, baseline 70), **R** (relay 469, baseline 259). **Phase 1 is done** |
| 2 | **done.** Merged: **H** (host 56, baseline 48), **C3**, **C2** (client 1972 with both). The whole solution builds and passes |
| 3 | **done.** Merged: **C5**, **C4** (client 2006, baseline 1919, 0 warnings). The shared helpers of the regression run (`lib.mjs`, `direct.mjs`) drive the new screens; tried on both kinds of stack |
| 4 | **done.** Merged: **G2** (five parts) and **D**. Regression run, firmware check, comparison with the mock, sweep and review: sections 7.5 and 7.6 |

Question 62 is answered (section 7.5): radios before firmware 2.8 are supported too.

### 7.2 Baseline

2026-12-23, at `b9be6ac`: a clean build of the solution with 0 warnings, and 2,871 unit tests passed, 0 failed.

| Project | Passed |
|---|---|
| `Shared` | 146 |
| `Client` | 1919 |
| `Server.Relay` | 259 |
| `Server.Services.Common` | 70 |
| `Server.Services.Access` | 35 |
| `Server.Services.History` | 158 |
| `Server.Services.Push` | 132 |
| `Server.Store` | 104 |
| `Server.Services` | 48 |

The projects are built one by one and then tested side by side with `--no-build`, at most four at a time: 27 s for all. No test opens a
fixed port. A project that fails there is run again alone before it counts as a failure.

### 7.3 Proofs of Phase 0

All four pass, and each control fails as it should. The throw-away copies are removed.

| # | Proof | Result |
|---|---|---|
| 1 | A wait in the relay's publish hook holds up that one client and nobody else | with 1 and with 64 clients held for 2 s in the hook: another web app's publish took at most 5 ms, a radio's under 1 ms, a new connect at most 3 ms, and the held client went on receiving. Its own next packet and its ping wait (the ping was answered after 1.9 s; the app allows 5 s). Control, one lock for all: others held up for 1.85 s |
| 2 | The reason of a refusal reaches the web app in the PUBACK | trimmed Release build, headless Chromium, the relay's WebSocket: `NotAuthorized` with `broadcast` = `not-approved`, and `unchecked` after a 2 s wait. Controls: an accepted packet and one of today's refusals carry no `broadcast` |
| 3 | A SUBSCRIBE with user properties works from the web app in a Release build | one channel, and 50 channels with 50 `member-proof`s in one packet, all accepted. Controls: without a proof the connection is closed; a hook that does not clear the properties gets them sent back |
| 4 | The derivations of the plan's section 5.2 agree with a second implementation | secret, signing key, sealing key, channel id, certificate, text signature and a sealed payload, for six channels, equal to Node's crypto (OpenSSL): `DirectChannelTests.PinnedVectors_*` |

### 7.4 Pinned public keys, for lane G1

  | Name | Expanded PSK (hex) | Channel id |
  |---|---|---|
  | Hikers | `000102030405060708090a0b0c0d0e0f` | `64dd86f2a965393ea5e1f0d22d65f4c6f929d200712a9df8ce9fbbbbe642fae2` |
  | Ridge | `000102030405060708090a0b0c0d0e0f` | `5a9a1696ddc6e604851b1178c59c52fa541a9f50577e806f108373f0444dec02` |
  | Hikers | `000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f` | `77cc3c89259f4ca8e5a77461b9d8f4421a7b80c4041411c58d6484a9443e9224` |
  | LongFast | `d4f1bb3a20290759f0bcffabcf4e6901` | `01d66ad81e58d41852f087c47cd6fff32f538cef5f5d6eb8497523b3131a8b3c` |
  | Open | `(none)` | `5e727f176a769a535d7303f1d35122871ada8af1f8ecc780d097540c214454fa` |
  | Café | `000102030405060708090a0b0c0d0e0f` | `af8f736d7c6a67e9c7fa41578c3d46ccf6bcb89c34c4ea15660eac88be7dff43` |

`LongFast` stands on the default key: `AQ==` expands to those 16 bytes. The certificate, the signature and a sealed payload of each are in
`RelayMessenger.Shared.UnitTests/DirectChannelTests.cs`.

### 7.5 What the run found and decided

**Question 62, asked and answered on 2026-12-23.** The contract (section 3) allowed a sealed message only when the other key of an approved
conversation has the node number `to`. Up to firmware 2.7 a radio's number comes from its hardware address and not from its key
(`NodeDB::pickNewNodeNum`, read in 2.7.26 and 2.8.3), so for such a radio the answer would always have been no. The user's last word:
**both are supported**, since 2.8 is still alpha. A message's request for Broadcast names the other person's node number (`PeerNode`), the
admin sees it, and the approval holds for it beside the number of the key. Written into the plan (4.3, 10, 11), the contract (3, 4, 9) and
the code of the contract (`f826784`). Lane A builds it, C3 sends the number and C2 asks whether the approval covers the number the app
would write to; H and G2 test it with a radio whose number is not its key's (`Program.cs` has such radios: a number in hex in place of
`canon`).

**The orchestrator's choices, not the user's:**

- **`WebTopic.Mode` stays in the list of a message's kinds until C2 has stopped sending it** (section 4 says it leaves the list at once).
  Otherwise the app of C1 could not send its `mode` notice, although C1 is to change nothing there. It goes with the constant.
- **`IAccessSubscriber`, `IAccessRequestLookup` and `IHubNotifier.AccessChangedAsync` went in Phase 0**, not in lane A: History and Push
  build against them, and only approved users needed them. `ServicesHub.AccessChanged` stands until C3.
- **The text signature moved from `ChannelSigner` to `DirectChannelKeys`**, with the key it is made with now.
- **Contents on `web/`:** a reaction carries the sender's names as a text does. Names longer than Meshtastic's (39 and 4 bytes) are not read.
  Records: `WebLocation` (`pos`), `WebPin` (`pin`).
- **One open request for each service and conversation**, whoever asked, so `pending` shows to every member. `ApprovalStatus.ByMe` says
  who may take it back. The hub's `ApprovalChanged` carries the state and the number.
- **`IApprovalRule` is handed what is approved**, so History never has to ask Access back, which would be a circle. It is asked as well when
  an approved channel gains a side.
- **An unencrypted channel's Broadcast side has members only under the name's own hash.** Otherwise anybody could name the packets of a
  channel that has a key as unencrypted. One key in 256 leaves that hash unchanged, so approvals and pages go by the whole id, never by name
  and hash.
- **`Membership`'s cache goes by the whole id.** Keyed as before, a certificate of one Direct channel would have passed for every other.
- **`side-taken`** names the taken side in the ProblemDetails member `side`. `BroadcastAnswer.Allowed` can be absent, which is no answer.

- **How the two servers connect, changed after the run (user, 2026-12-23), before any server had v0.4.** Three steps on one day: a third WebSocket from Relay Services
  in place of the relay's HTTP call ("three similar shaped connections, history, push and admin"); then an endpoint of the relay for Relay Services alone, so that the
  firewall does the filtering, and a key pair in place of every password between the two. An address filter in the relay (`ServicesFrom`) was built in between and
  taken out again. Sections 5 and 6 still describe the HTTP call. My choices: `/approval` without MQTT, so that the connections that carry packets stay listen-only; one key for all
  three; `relay.key` in the state folder, made by itself, never replaced; `RelayServices:AsksForApproval` for a relay that shall not ask (as the plain stacks of the
  regression run); the key or the endpoint alone already counts as registered.
- **History and the store (lane S):** an admin's purge keeps the joined times, which go only with the approval. `status` can answer 503 while the store is
  down. 10,000 joined members at most for each bucket. A deletion the store missed is made up when it answers again. History sends `StatusChanged` only when
  something was deleted, so the app asks or syncs on `ApprovalChanged` for history, and that is where a member joins (for C3).
- **A store that is down never blocks a Broadcast approval**, also when it adds a second side to a channel with approved history: Access takes
  `not-ready` for an added side as no objection (contract, section 8).
- **Known limit, as today:** nothing of a message conversation with a radio before firmware 2.8 is stored, in either direction: a radio's sealed message is
  filed by the numbers of the two keys, and a web app's only when its `app-to` key has the packet's `to` as its number.
- **When C3 is merged**, `StorageUsageEntry.Untrusted` becomes `Unproven`, with the left-standing members.
- **An admin's answer names the request it was shown** (`ApprovalBody.AtMs`, 409 `changed`, `8ea4fdd`). Found by lane A: who asks could withdraw
  and ask for something else after the admin had opened the list, and the tap would have approved that. A yes that changes an earlier no names that no.
- **Access (lane A):** two sides of a channel are one channel once an admin has approved a request that names both, never by asking. A no keeps
  the number that was asked for, and a later yes approves that. Without an admin key the approvals' routes are not there.
- **The app (lane C1):** the gate is `MeshGate`, asked by `MqttService` as the last thing before a packet leaves. A new channel gets a random
  32-byte key. When all eight numbers are taken, 7 is offered. A saved channel's name and key cannot be edited. In saved channels `Mode` is
  required (0 Broadcast, 1 Direct), so scripts that seed `mesh_channels` must write it, with `Number` for one on the air (G2).
- **The relay (lane R):** 50 channels are a hard limit; the 51st closes the connection. Where it asks, it also refuses an envelope with a deciding field
  that is repeated or in another form, because a radio might read it otherwise. Half of the settings for Relay Services count as
  registered and unusable. Two guard tests (`RadioSafety_AWebTopic_NeverReachesARadio`, `AppHeaderTests`) got the new topic form, no other change.
- **The servers together (lane H):** no fault found. Its catch: `TestRelay.SentinelAsync` was content with a marker from an earlier call, so the second half
  of two radio-safety tests waited for nothing. It waits for its own marker now, and all of them still pass.
- **The app's approvals (lane C3):** the server is told a channel's Broadcast side only once it has a number or a Broadcast message was seen in it.
  Asking for notifications also turns the asker's own switch on, asking for history "Load history". The mock's "Clear all" for requests is not
  built: the contract has no route for it. A second device sees an approval under an open request for another node number as "waiting".
- **Deleted from `Shared`:** everything of leases, keeps and approved users, and the kind `mode`. `Untrusted` is `Unproven`.
- **The app's rule (lane C2):** `BroadcastRule` is asked by the router and again by `MeshGate`. The gate passes only packets of our own node. It
  found and fixed a fault of its own: a radio's message under a channel's key was acknowledged by the channel's approval, not the
  conversation's. A message to a radio needs a channel the radio was heard on, where the user sends on Broadcast, or proof that the radio has
  our key already. For a person the app asks the admin first, and the user chooses Broadcast again once it is approved.
- **Pins and positions (lane C5):** a pin's places are kept on the device (`MapPinBook`, `map_pins`); a change and a delete go to each of them, never to
  another. Only the maker adds places. A pin in a message shows on the map whatever channels are checked, and adds no unread mark. Switching a
  channel between Direct and Broadcast sends the live position again. To put into `ConversationsView`: the lines of `Router.PinLines(peer)` between the
  messages by time (`LocationPinLine`), drawn again on `Router.Pins.OnChanged` and `Router.OnSendQueueChanged`; no empty-thread text when there are pins.
  For G2: `waypoint-channel` is gone (`19-map-channels.mjs`); new are `waypoint-to`, `waypoint-place` (`data-place`), `waypoint-place-why`, `pin-notice`,
  `pin-details`, `pin-place`, `pin-status`, `pin-offer`, `conv-pin`, `conv-pin-status`, `position-notice`.
- **Added by the orchestrator:** a position that waits for the connection is taken back when location goes off or the channel shares it no more, on
  both ways; deleting a conversation takes its pins off the map.
- **A message is mapped back to the node that holds the key** (`NodeService.NodeOf`): a radio before 2.8 has another number than its key's.
- **For Phase 4's firmware check:** 2.7.26 and 2.8.3 run with a simulated radio from a config file, their ports forced to 127.0.0.1; set up in the
  orchestrator's scratch folder (`fw/node.sh`, `fw/m.sh`).
- **The gate also refuses any packet that is not from this device's own node** (C2), so nothing received can go out whichever code asks.
- **`IApprovalStates` keeps the last answers on the device** (C3). With Relay Services down an approved channel is still tried on Broadcast, the
  relay refuses, and the message says so.
- **The release scripts and `.gitignore`** know `approvals.json`, `Access:RelayKey`, `Store` and `Approval` (done by the orchestrator; no lane owned them).
- **Regression run:** a script with `-registered` in its name runs on the stack whose relay has Relay Services registered. Every stack has a
  store now. For lane G2: scripts 25, 30, 31, 33, 39, 40 and 41 still call removed commands, and `keepHistory`, `historyState`, `access`,
  `openAdmin` (`lib.mjs`), `dmTitles` and `openDm` (`direct.mjs`) drive screens that go. `showcase/showcase.mjs` needs the new screens too.

- **The screens (lane C4), checked by the orchestrator beside the mock.** Changed at the merge:
  - **Joining asks nothing**, also for a link with several channels; the "Join channel" page is gone. Only a name that is there with another key asks.
    What the page said about a position is a dialog after joining ("The link asks for your position ... It stays off until you turn it on."),
    and `notify=1` makes the notification popup ask, also where the browser allows notifications already; nothing is on before the user says so.
  - **"Share my position"** in place of "Broadcast Position", as in the mock: "Broadcast" is the way to the mesh and nothing else. All position texts follow.
  - **Position requests** show, count and are answered only where the user sends on Broadcast (`ChannelConfig.AnswersRequests`). Turned off in a Direct
    channel, or moved away from one, sharing takes the requests' switch along: nothing the user cannot see starts answering later.
  - "Turn on location?" asks when the user lets a channel share the position. It used to ask at joining, which shares nothing any more.
  - A pin in a message stands in its thread by its time.

- **The firmware check** (2.7.26 and 2.8.3, simulated radio from a config file, sealing on, a relay with Relay Services registered; all on 127.0.0.1).
  On a channel nobody approved the two radios talk as before, the web user reads both, and what she writes goes Direct and reaches neither. Once the
  channel is approved both hear her and learn her key. A radio's sealed message to her is shown, her text field is closed, and she acknowledges
  nothing. Once the conversation is approved her answer arrives sealed ("Delivered to recipient" on her side), and both radios log her
  acknowledgment. The same with both versions. Taking the channel's approval back works, too.
  - A radio announces itself at most once in 10 (2.7) or 30 minutes (2.8), also over a restart. Until then a web user cannot open its sealed message:
    the app holds it, asks, and opens it as soon as the key comes.
- **The fresh reviewer** found no way for anything stored or received onto `msh/`, no key on a server, and nothing that passes without an approval but
  the second point here. Fixed, each with a test:
  - One request can put two channels together (the server cannot tell), and the admin saw one name. The admin's app now compares the two sides where it has
    the channel or its key is a public one, says so and offers no "Approve"; where it cannot tell, it says that (`ConversationIds.Compare`).
  - A sealed envelope with a channel's hash in it was asked about as a message, and a radio would try it on its channels. The relay refuses it now.
  - A no that is turned into a yes shows the node numbers and the public key it holds, as a request does.
  - "You asked for" listed a channel's request twice. "Ask the admin" in a pin's details never worked for a channel. A NodeInfo on `web/` counts only under
    the key that was asked. Reading a message's approval cost work over all conversations. An admin's open settings page fetched the list on every
    node update. "Save" stayed on after saving a name. Four texts said something untrue.
- **Not taken from the review:** a stored message whose sender's key is unknown still makes the app ask that radio for its NodeInfo (a new packet of its
  own, once a day at most, only where the user sends on Broadcast). That was so before this change, and tests from before hold it. `AGENTS.md` says it now.
- **Regression run:** six plain groups and the registered one. `run-all.sh` approves LongFast's Broadcast on the registered stack before 01 to 03.

**Found:** a refused subscription is answered "granted" in the SUBACK before the connection closes, because the relay sets no reason code. Lane
R sets `NotAuthorized`, since the app may write to a channel once its SUBACK is in.

### 7.6 The result

**Unit tests:** 3,327 passed, 0 failed (baseline 2,871), and the solution builds from scratch with 0 warnings.

| Project | Passed | Baseline |
|---|---|---|
| `Shared` | 179 | 146 |
| `Client` | 2014 | 1919 |
| `Server.Relay` | 468 | 259 |
| `Server.Services.Common` | 73 | 70 |
| `Server.Services.Access` | 96 | 35 |
| `Server.Services.History` | 172 | 158 |
| `Server.Services.Push` | 142 | 132 |
| `Server.Store` | 127 | 104 |
| `Server.Services` | 56 | 48 |

**With the endpoint and the key of Relay Services (v0.4.1):** 3,327 passed, 0 failed: `Server.Relay` 460, `Server.Services.Common` 82, `Server.Services.Access` 94,
`Server.Services` 57, the others as above. The tests that are gone tested the HTTP call, its key and the passwords. The complete regression run had 940 checks passed and 2
failed. HR.4 was the script's fault: it counted a packet that the page had loaded before it was hidden. It compares the packets now, passes with the
situation forced, and fails in a control where the page is never hidden. RC.7 passed six times after that; its icon waits by a timer and then asks the
wall clock, as since v0.3, so a clock that is set back at that moment hides it until the next render.

Tests of before that are gone tested what is gone (leases, keeps, approved users, the `mode` notice, renaming a channel, the join page, the timed
announcement) or have a successor under another name. The list of names was read one by one.

**Regression run** (56 scripts in six plain groups and one registered, 27 minutes): the last complete run had 941 checks passed and 1 failed. That one read the
page in the instant between the hub's news of a request and the answer that says whose it is; the script waits for the button now, and passed three times after
that. The complete run before it had no failed check in the six plain groups.

**The goals of section 1**, each checked on the merged code:

| # | Checked by |
|---|---|
| 1 | `ADirectChannel_PublishesNothingOnMsh`, `MeshGate` read, regression script 53, both firmwares |
| 2 | lane C1's tests, scripts 17 and 53 |
| 3 | `AMessage_GoesOneWay_ByItsChannelsMode`, `AMember_ReadsBothWays_WhicheverModeTheyChose`, scripts 44 and 53 |
| 4 | the relay's `BroadcastApprovalTests` and `BroadcastEnvelopeTests`, the guard read line by line, `TogetherTests`, scripts 54 and 55, both firmwares |
| 5 | the tests of Access, History and Push, scripts 02, 22, 38, 39 and 40; the sweep of section 6 finds no approved user, lease or keep |
| 6 | `NoServicesAssembly_HoldsStoredHistory` |
| 7 | Push's tests, `ModuleRuleTests`, script 38 |
| 8 | every screen of the mock photographed on a registered stack at 390 and 1280 px and compared |
| 9 | every guard named in the root `AGENTS.md` exists and passes; the fresh reviewer followed all paths onto `msh/` and to the servers |

**Speed:** with a large history coming in, on a slowed-down browser, the longest pause is 231 ms, as before this change (script 26, measured the same way on
`b9be6ac`).
