# Web notifications: new messages while the app is open but not in front

Status: **Built 2026-12-11** (branch `web-notifications`, not committed or deployed). Unit tests: client 1266, server 218, shared 38,
all green, 0 warnings. Regression: `37-notifications.mjs` 32 of 32 (at 412 and at 1280 px), 07 and 22 green, and the full
`run-all.sh` 629 passed, 0 failed. Not yet checked on real devices (Android Chrome as an installed app, iPhone as a Home Screen
app). The build was split into packages for parallel workers (see "Execution"); what was decided on the way is under "Decisions
made while building".

The goal: while the page is hidden (another tab, a minimized window, another app on a phone) a new message today only
shows as an unread count when the user comes back. This adds:
- an opt-in local notification for live channel texts and direct messages;
- a header bell that works like the location pin;
- a reorganized Settings page; History moves to the Connection tab.

Built on the browser's **Notifications API** (web notifications) in its service-worker form,
`ServiceWorkerRegistration.showNotification()` (persistent notifications), with the Page Visibility API and the service
worker's `notificationclick`. This is **not Web Push** (the Push API): nothing is sent from a server, the running page shows
the notification itself, so it stops when the browser or phone pauses the page. Web Push would be a separate, later feature.

## Ground rules (binding on every part of this plan)

- **Client only.** No relay change, no push service, no extra radio traffic.
- **Radios never receive old packets**, and notifications never change that: nothing here publishes.
- **History is never notified.** Only live channel texts and DMs, never loaded history, positions, our own messages or
  repeats.
- **Git and releases:** no git actions by workers; releases are asked for (root `AGENTS.md`).

## Facts the design rests on (checked)
- **Android:** Chrome refuses `new Notification()` (TypeError "Illegal constructor"). Only
  `ServiceWorkerRegistration.showNotification()` works, and the page gets no `onclick`.
  - So every platform shows notifications through the service worker, and taps come back through its `notificationclick`.
  - Sources: [blink-dev PSA](https://groups.google.com/a/chromium.org/g/blink-dev/c/BygptYClroM),
    [MDN showNotification](https://developer.mozilla.org/en-US/docs/Web/API/ServiceWorkerRegistration/showNotification),
    [Chrome blog](https://developer.chrome.com/blog/notifying-you-of-changes-to-notifications).
- **iPhone:** permission can be asked only from a tap in a Home Screen web app (iOS 16.4+); a Safari tab has no
  `Notification`. Source: [Apple](https://developer.apple.com/documentation/usernotifications/sending-web-push-notifications-in-web-apps-and-browsers.md).
- **Service worker:** `wwwroot/service-worker.js` already registers and caches `layers/` only. It gains `notificationclick`
  and still intercepts no other fetch.
- **`navigator.serviceWorker.ready`** never resolves when no worker is registered, so it must be guarded with a timeout.
- **Visibility:** `IPageVisibility` / `PageVisibilityInterop` already exist (scoped, `Program.cs`); its `StartAsync` is
  idempotent.
- **Read markers:** `ConversationsView.SyncThread` calls `ConversationService.MarkRead` on every refresh while a thread is
  open, even while the page is hidden.
- **Held DMs:** a DM held until its sender's key is known keeps its own `Replayed` flag while the page stays open
  (`MessageRouterService`, release of `HeldDm`), so a live one can be released much later as live: the notification needs
  an age guard. Held DMs saved across a reload (`mesh_held_dms`) come back as replayed and never notify.
- **Conversation ids:** `MessageTombstones.ConversationId(ConversationKey | ChatMessage)` gives `c:Name` / `d:node`, and
  `KeyOf(id)` reverses it.
- **Relay clock:** `MessageRouterService.RelayNowUtc` gives the relay's time (it adds `IMqttService.RelayClockOffset`).
- **Pull start:** in Blazor WASM a JS call made before the handler's first await runs inside the tap. This is how
  `LocationSharingService.StartSharingAsync` raises the location prompt.

## Behaviour (all decided)

### Which messages notify
- `MessageRouterService.AddMessage` raises `OnIncomingText(ChatMessage)` only when the message is not replayed, not
  outgoing and not pending.
  - It fires after the dedupe and tombstone checks, so repeats and deleted messages never raise it.
  - Positions and NodeInfo never get there.
- `NotificationService` notifies when all of these hold:
  - the switch is on and permission is `granted`;
  - the page is hidden (`IPageVisibility.IsVisible == false`; JS checks `document.visibilityState` again when showing);
  - the message reached the relay less than 5 minutes ago (`RelayMs` against `MessageRouterService.RelayNowUtc`; a
    message without `RelayMs` uses its `TimestampUtc`);
  - for a channel, its `Notify` is on (DMs always).
- **"In front"** means `visibilityState === 'visible'`. Only a hidden tab, a minimized window or the app out of sight
  notifies; a desktop window behind another window does not.

### One notification per conversation
- `tag` = conversation id, with `renotify: true`, so a new message replaces the old notification and alerts again, every
  time.
- `data.conversation` = the id. `icon` = `icon-192.png`. No `badge`: Android draws the badge from the image's alpha, and
  the opaque app icon would show as a white square, so the browser's own small icon is used.
- Wording (`NotificationText`):
  - Title: the channel name, or the sender's name for a DM.
  - Body with "Show message text" on: `Sender: text` for a channel, `text` for a DM, cut to 140 characters with `…`.
  - Body with it off: `New message from <sender>`.
- Clearing:
  - The service keeps the set of tags it has shown and closes a tag only while the page is visible:
    - on `ConversationService.ConversationRead(key)`, raised by every `MarkRead` call;
    - on `IPageVisibility.Changed(true)`, for `AppNavigationState.OpenThread`, but only while that thread is on screen
      (`CurrentView` is Conversations, or Map with `MapChatDocked`); `OpenThread` stays set while another tab is shown.
  - A deleted conversation or a removed channel closes its tag; "Delete all" (`DeleteAllAsync`) closes all of them.
  - Turning the switch off closes all of them.
- Tap: the service worker closes the notification and looks for app windows
  (`matchAll({type:'window', includeUncontrolled:true})`).
  - If there are any, it posts `{type:'rm-open', conversation:id}` to each window first, then calls `focus()` on the first
    inside a try. `focus()` throws when the click isn't real, as in the regression run.
  - The handler starts the work, then calls `event.waitUntil(work)` inside a try: `waitUntil` throws on an untrusted
    (script-dispatched) event, which is how the regression run taps a notification.
  - The page side calls `navigator.serviceWorker.startMessages()` when it starts listening, so messages sent before Blazor
    is ready are delivered instead of held.
  - With no window, it calls `openWindow('./#open=' + encodeURIComponent(id))`.
  - The page calls `NotificationService.OnOpened(id)` → `AppNavigationState.OpenConversation(KeyOf(id))`. An unknown
    channel opens nothing.
  - `Index.razor` takes `#open=` on first render and cleans the address, as `TakeInvite` does.
- Test notification: shown only when the user turns notifications on (never on a load). It is forced past the visibility
  check, with tag `relay-test`, title "Relay Messenger" and body "Notifications are on. You'll get them while the app is
  running."

### Permission and the switch ("pull start", as location)
- **The tap:** `StartAsync()` calls `INotificationInterop.RequestPermissionAsync()` before anything else is awaited.
  Support and permission were read at load; there is no prompt on load.
- **Saving:** `notify_prefs` (localStorage JSON `{"Enabled":bool,"ShowText":bool}`; ShowText defaults to true).
  - Enabled is saved only once permission is granted and the test notification has gone out.
  - Turning the switch off saves false.
  - Unreadable data means the defaults.
- **States:** `NotificationSignal` has the same four values and CSS as `LocationSignal`
  (`pref-switch-yellow|red`, `pref-summary-yellow|red`, the steady line `pref-summary-steady`).

| State | Switch | Bell | Line under the title (`notify-switch-note`) |
|---|---|---|---|
| never tried | off, grey | grey, crossed out | "Get a notification for new messages when the app isn't in front. Your browser will ask for permission." |
| asking | on, yellow | yellow, outline | "Waiting for your browser's permission…" |
| allowed | on, green | green, filled | "On: you'll be notified of new messages when the app isn't in front." |
| question closed (`default` after a request) | off, red | red, crossed out | "The question was closed without an answer. Turn this on to try again." |
| refused (`denied` after a request) | off, red | red, crossed out | "Your browser blocks notifications for this site and won't ask again. Allow them as described here, then turn this on again." + steps |
| was on, now `denied` | on, red | red, filled | "Your browser now blocks notifications for this site. Allow them as described here, then turn this off and on again." + steps |
| was on, now `default` | on, red | red, filled | "Your browser no longer allows notifications for this site. Turn this off and on again to allow them." |
| showing failed (no worker, timeout) | off, red | red, crossed out | "Couldn't show a notification: <reason>" |
| unsupported / insecure / iPhone in Safari | disabled | grey, crossed out | the text below, shown as `notify-unavailable` |

- **Unavailable texts:**
  - Not supported: "This browser can't show notifications. Try a current Chrome, Safari, Firefox or Edge."
  - Insecure page: "Notifications need a secure connection (HTTPS or localhost)."
  - iPhone in Safari: "On iPhone, notifications work only for an app on your Home Screen: tap Share, then Add to Home
    Screen, and open the app from there."
- **Steps for blocked notifications** (`notify-steps`; this device only, right under the switch):
  - iPhone: "iPhone or iPad: open Settings > Notifications, find Relay, and turn on Allow Notifications."
  - Android: "Android: tap the icon at the left end of the address bar > Permissions > Notifications > Allow. For the
    installed app, long-press its icon > App info > Notifications."
  - Computer: "Computer: click the icon at the left end of the address bar, allow Notifications or reset the permission,
    then reload the page."
- **No jump:** the line under the title keeps a fixed height, and `ShowBlockedSteps => IsBlocked || _starting && _blockedBeforeStart`
  (location's rule), so the steps stay on screen during a retry.
- **Always under the switch** (`notify-footer`):
  - Default: "Works while the app is open or just in the background. Your phone may pause it after a few minutes; you'll
    then see new messages when you come back."
  - iPhone/iPad: "Works only while the app is open. iPhone pauses it almost at once when you leave the app, so you'll
    mostly see new messages when you come back. The app must be on your Home Screen."
- **"Show message text"** (`notify-show-text`): on by default. It acts on tap and is saved at once. Its summary reads:
  Off shows only "New message from <name>".
- **Permission is read again** at load and in `Index.OnAppVisible`.

### Header bell
- In the app bar, beside the location pin (`app-notify`), and in the sidebar beside the location status (`side-notify`).
- Colour classes are the pin's: `ok` green, `wait` yellow, `off` red, `idle` grey.
- Shape:
  - `bi-bell-fill` while on and working or red;
  - `bi-bell` while asking;
  - `bi-bell-slash` while off or unavailable.
- Tapping it calls `AppNavigationState.OpenSettingsGroup(SettingsGroup.Notifications)`.
- The label is the state plus "Open notification settings."
- No bar under the header.

### Settings and Connection layout
- **Settings:**
  - Node: User, Security, Channels (the drill-down moves up, last in Node).
  - "Mesh" is renamed **Device**: Position, Notifications, Node database.
  - The History accordion leaves Settings: remove `SettingsGroup.History` and add `SettingsGroup.Notifications`.
  - The Notifications accordion (`bi-bell`) shows the live state as its summary: "Off", "Waiting for permission",
    "On · when the app isn't in front", "Blocked by the browser", "Needs permission again" or "Not available here".
- **Connection tab:** Relay, Set up a radio, **History**, Admin (admins only), Debug.
  - History is moved from `Views/Settings/HistorySettings.razor` without changes: leases with Withdraw and Withdraw all,
    or "Keeping history" for anonymous users, and the three notes.
  - Its title is `<h2 class="pref-section-title">History</h2>` (`data-testid="history-section"`).
- **Channel editor:** a "Notifications" section after Map.
  - It holds the switch "Notify me about this channel" (`channel-notify`), with the summary "New messages here show a
    notification while the app isn't in front."
  - It is part of the draft, saved with the title-bar Save, and counts in `HasChanges`.
  - While the device switch is off, an amber hint shows (`channel-notify-hint`): "Notifications are off on this device."
    plus a link, "Turn them on in Settings", that opens the Notifications group.
- **`ChannelConfig`:** gains `bool Notify = true`, added last. Old saved data loads as on.
  - Invite links never carry it.
  - `JoinAsync` / `ApplyOffer` keep it on a key replacement, and a new channel starts on.
  - `ChannelList`'s order Save keeps each record.
  - The channel editor rebuilds the record with `new ChannelConfig(...)` (`ChannelEditor.razor`, the edit and add paths),
    which would reset Notify to on. It keeps `_notify` / `_openedNotify` like `_showOnMap` and saves
    `ChannelService.MergeShowOnMap(_notify, _openedNotify, c.Notify)` (the same draft-versus-stored rule; the helper is
    generic and is reused, not copied).

## Contracts (fixed in phase 0; workers code against these)

**JS, `window.relayMessenger.notifications`** (`wwwroot/js/notifications.js`, linked in `index.html` with `?v={build-version}`):
- `read()` → `{ support: 'ok'|'none'|'insecure'|'ios-browser', permission: 'default'|'granted'|'denied', device: 'ios'|'android'|'desktop' }`.
  The device comes from `relayMessenger.ui.device()`.
- `request()` → a permission string. `Notification.requestPermission()` is its first statement, with the callback form as
  a fallback.
- `show({ tag, title, body, conversation, force })` → `'shown' | 'visible' | 'no-worker' | 'error:<message>'`.
  - It checks `getRegistration()` first and races `ready` against a 5 s timeout.
  - Unless `force` is set, a visible page returns `'visible'` and shows nothing.
- `close(tag)` and `closeAll()`, both through `registration.getNotifications()`.
- `listen(dotNetRef)` calls `dotNetRef.invokeMethodAsync('OnNotificationOpened', id)` on `rm-open` worker messages.

**C#, `Interops/NotificationInterop.cs`:**
```csharp
public sealed record NotificationEnv(string Support, string Permission, string Device);
public sealed record NotificationRequest(string Tag, string Title, string Body, string Conversation, bool Force = false);
public interface INotificationInterop
{
    Task<NotificationEnv> ReadAsync();
    Task<string> RequestPermissionAsync();          // must be the first call from a tap
    Task<string> ShowAsync(NotificationRequest request);
    Task CloseAsync(string tag);
    Task CloseAllAsync();
    Task ListenAsync(Func<string, Task> onOpened);  // DotNetObjectReference with [JSInvokable] OnNotificationOpened
}
```
- Registered with `AddScoped<INotificationInterop, NotificationInterop>()`.
- JS errors become `"unsupported"` / `"error:..."`, never exceptions out of `ReadAsync` or `ShowAsync`.

**C#, `Services/NotificationService.cs`** (scoped, public surface):
- **Types:**
  - `enum NotificationSignal { Off, Working, Looking, Problem }`
  - `enum NotificationAvailability { Available, NoSupport, Insecure, IosBrowser }`
- **Constructor:** `(INotificationInterop, MessageRouterService, ConversationService, ChannelService, IPageVisibility,
  IStorageInterop, AppNavigationState, ILogger<NotificationService>)`. Relay time comes from
  `MessageRouterService.RelayNowUtc`, so no clock or MQTT dependency is needed.
- **State properties:** `IsLoaded`, `IsOn`, `ShowText`, `Permission`, `Device`, `Availability`, `Signal`,
  `IsBlocked`, `ShowBlockedSteps`, `LastError`
- **Text properties:** `Note`, `Summary`, `Footer`, `UnavailableText`
- **Event:** `event Action? OnChanged`
- **Methods:**
  - `Task LoadAsync()`
  - `Task StartAsync()`
  - `Task StopAsync()`
  - `Task SetShowTextAsync(bool)`
  - `Task RefreshPermissionAsync()`
  - `Task OnOpenedAsync(string conversationId)`
  - `internal Task OnIncomingAsync(ChatMessage)`, for tests
- **Pure helpers, same file or `Services/NotificationText.cs`:**
  - `NotificationText.Title(ChatMessage)`, `Body(ChatMessage, bool showText)`
  - `NotificationHelp.Note(...)`, `BlockedSteps(device)`, `Footer(device)`, `UnavailableText(availability)`,
    `Summary(...)`, holding all the wording above
  - `NotificationBell.Icon(signal, on, availability)`, `CssClass(signal)` (= `LocationPin.CssClass` mapping),
    `Title(...)`, `Short(...)`

**Events added to existing services:**
- `MessageRouterService.event Action<ChatMessage>? OnIncomingText`
- `ConversationService.event Action<ConversationKey>? ConversationRead`, raised by every `MarkRead`
- `ConversationService.event Action<ConversationKey>? ConversationRemoved`, raised by `DeleteConversations` (each key) and
  `ForgetChannel` (when it forgets)
- `ConversationService.event Action? AllRemoved`, raised by `DeleteAllAsync`

**Test ids** (fixed, used by the regression script):
- Settings switches and texts: `notify-switch`, `notify-switch-note`, `notify-steps`, `notify-unavailable`,
  `notify-footer`, `notify-show-text`
- Bell: `app-notify`, `side-notify`
- Channel editor: `channel-notify`, `channel-notify-hint`
- Connection: `history-section`
- The settings accordion gets `data-testid="settings-notifications"` on its summary row.

## Execution: phases and fan-out

Rules for every worker (put them in each prompt):
- `model: sonnet`, no worktree: the phase 0 contracts are uncommitted (git is on hold), so a worktree would miss them.
- Edit only the files the package owns. If another file needs a change, say so in the report; never touch it.
- No git and no regression stack. Never read `bin/`, `obj/`, `TestResults/` or `wwwroot/_framework/`.
- Build and test only under the build lock, so concurrent builds don't fight over `obj/`:
  `UseSharedCompilation=false MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 flock /tmp/claude-1000/relaymessenger-build.lock dotnet build|test <explicit .csproj> --nologo -v q 2>&1 | tail -40`
- Keep your own files compiling at every step: write a new file whole before anything refers to it, and never leave a
  half-edited file between builds. The workers share one checkout, so one broken file breaks everyone's build.
- A build error in a file the worker doesn't own belongs to another worker: wait a minute and build again (up to 10
  times), then report it if it remains. Never fix it.
- Read the root `AGENTS.md`, `RelayMessenger.Client/AGENTS.md` (the parts named in the package) and this plan's
  Behaviour and Contracts sections first.
- Report back: files changed, tests added, the build/test result, and anything outside the package that is needed.

### Phase 0: contracts (main session, sequential, about 20 min)
1. Confirm no regression stack is running (`pgrep -f run-all.sh`, port 5001 free): the dev server serves `wwwroot` from source.
2. Add the contract code as compiling stubs:
   - `INotificationInterop` + records + a `NotificationInterop` class whose methods throw `NotImplementedException`;
   - the `NotificationService` public surface (stub bodies), the enums and the helper class signatures;
   - the three new events (declared and raised: `OnIncomingText` in `AddMessage` under the rule above,
     `ConversationRead` in `MarkRead`, `ConversationRemoved` / `AllRemoved` in the delete and forget paths);
     `OnIncomingText` is raised right after `OnChatMessage` when `!replayed && !msg.IsOutgoing` (an inbound message is
     never pending, and our own copies from another device come in through `HandleOwnText` as outgoing);
   - `ChannelConfig.Notify`;
   - `SettingsGroup`: add `Notifications`, remove `History` (fix the compile references only: `SettingsView.razor` and
     `AppNavigationStateTests.cs`, which toggles `History` and should use another group);
   - DI registrations in `Program.cs`.
3. Clean build of the solution, then the client unit tests: green before fanning out.

### Phase 1: parallel workers (each owns disjoint files)
| Worker | Owns | Does |
|---|---|---|
| **W1 core** | `Services/NotificationService.cs`, `Services/NotificationText.cs`, `UnitTests/NotificationServiceTests.cs`, `UnitTests/NotificationTextTests.cs` | Implements the service (state machine, prefs, decisions, age guard, tag set, clearing, `OnOpenedAsync`) and all helpers and wording. Unit tests (Moq on `INotificationInterop`, `IPageVisibility`, `IStorageInterop`, and `IMqttService` for the router's relay clock): the request is the first interop call of `StartAsync`; every state row of the table; a load never prompts; the decision cases (live channel and DM while hidden yes; visible, off, channel off, history, own, older than 5 min no); one tag per conversation; show-text wording; closing only while visible, on becoming visible only when the thread is on screen, and all on off or on "Delete all"; a show timeout leads to the red error. Each guard is checked once by reverting it. |
| **W2 browser side** | `wwwroot/js/notifications.js`, `wwwroot/service-worker.js`, `wwwroot/index.html` (script tag only), `Interops/NotificationInterop.cs` (implementation), `Services/OpenLink.cs` + `UnitTests/OpenLinkTests.cs` | JS per the contract; worker `notificationclick` (`waitUntil`, post before focus, try/catch, `openWindow` fallback) and its header comment updated; the interop with a `DotNetObjectReference`; `OpenLink.TryTake(uri, out id, out clean)` for `#open=` (pure, tested). Spike first: a standalone headless Chromium on a static scratch page served from localhost on a free port (not the regression stack) showing whether `showNotification` and `getNotifications()` work headless. Report the result for W5. |
| **W3 data** | `Services/ChannelService.cs`, `Services/MessageRouterService.cs`, `Services/ConversationService.cs`, `Services/ChannelInvites.cs`/`ChannelLink.cs` if touched, `UnitTests/ChannelNotifyTests.cs`, router and conversation tests | Finishes `Notify` (join/offer keeps it, invite never carries it, save/merge paths keep it) and tests: old JSON loads as on, an invite doesn't carry it, a key replacement keeps it. Tests for `OnIncomingText` (live yes; replayed, own, duplicate, deleted, a held DM saved across a reload no) and for `ConversationRead` / `ConversationRemoved` / `AllRemoved`. |
| **W4 settings UI** | `Views/SettingsView.razor`, `Views/Settings/NotificationSettings.razor` (new), `Views/Settings/ChannelEditor.razor`, `Views/ConnectionView.razor`, `Views/Settings/HistorySettings.razor` → `Views/HistorySection.razor`, `wwwroot/css/prefs.css`, `Services/AppNavigationState.cs`, `UnitTests/AppNavigationStateTests.cs` | The new Settings order and names; the Notifications accordion with the switch, note, steps, unavailable text, footer and show-text switch (location's `Tint` pattern, `@bind:get` / `@bind:set` → `StartAsync` / `StopAsync`); the channel editor section in the draft with the hint (`_notify` / `_openedNotify` saved through `MergeShowOnMap` on both the edit and add paths, and counted in `HasChanges`); History moved to Connection between "Set up a radio" and Admin. |
| **W5 shell + regression** | `Pages/Index.razor`, `wwwroot/css/app.css`, `RelayMessenger.RegressionTests/browser/37-notifications.mjs` (new), `RelayMessenger.RegressionTests/REGRESSION.md`, `RelayMessenger.RegressionTests/scripts/run-all.sh` (add 37 to a group), `RelayMessenger.RegressionTests/AGENTS.md` | Index: the header bell and sidebar item (`NotificationBell`), `Notifications.LoadAsync` + `ListenAsync` at start, `RefreshPermissionAsync` in `OnAppVisible`, `#open=` via `OpenLink` on first render. Regression script written but **not run** (the stack is off-limits in phase 1); W2's spike result decides real notifications or a recording wrapper around `showNotification`. Prompt answers come from an init-script stub of `Notification.requestPermission` that also overrides the `Notification.permission` getter (the 'granted' answer also calls `Browser.grantPermissions(['notifications'])`, because `showNotification` checks the real permission); "taken away later" uses `Browser.setPermission`; hidden uses the `visibilityState` stub from 30-history-recovery plus a dispatched `visibilitychange`; a tap is a `NotificationEvent('notificationclick', {notification})`, built from `registration.getNotifications()` and dispatched in the service-worker target (found in the DevTools `/json/list` as type `service_worker`). Checks NT.1+: states and bell for a–h; the text doesn't move during a retry from blocked; the test notification; hidden live text → one notification with the right tag, title and body, a second replaces it; nothing while visible, for history or for our own; show-text off; channel off; a tap opens the thread; opening clears it; Settings order; History on Connection between "Set up a radio" and Admin. Rows go in `REGRESSION.md`. |

Dependencies inside phase 1:
- W4 and W5 use the stubbed `NotificationService` surface; its real behaviour comes from W1.
- W5's script needs W2's spike result, so W5 does the Index part first.
- Nothing else waits on another worker.

### Phase 2: integration (main session)
1. Wait for all five. Fix the seams they reported, then run a clean build of the solution (0 warnings) and all three
   unit-test projects.
2. Code review of the whole diff (`/code-review`-style pass: correctness first, then the radio-safety rule: nothing new
   publishes).
3. Regression, under the stack lock as `RelayMessenger.RegressionTests/AGENTS.md` shows:
   - `37-notifications.mjs` alone first;
   - then 07-location and 22-history-switch (they touch the switches and settings that moved);
   - then the full `scripts/run-all.sh`, required because saved preferences and the channel record change.
   - A failure in 37 is fixed and rerun on a fresh build (a script failure is not a product failure until rerun).
4. Screenshots of states a–h, the Settings page, the Connection tab and the channel editor at 412 px and 1280 px; look at
   each.

### Phase 3: docs (one Sonnet worker, parallel with phase 2 step 3, Markdown only)
- **W6 docs:**
  - `RelayMessenger.Client/AGENTS.md`: a Notifications bullet; the service-worker line ("caches layers only") now names
    `notificationclick`; the Settings layout and History on Connection; the header bell next to the pin.
  - `docs/architecture.md`.
  - `docs/history-plan.md`, `docs/history-switch-plan.md`: where Settings → History went.
  - `README.MD`: the feature list.
  - This file: set Status to Built, with the date and the regression result.
- Then the main session checks the docs against the final code.

## Verification summary
- **Build:** clean, 0 warnings, all unit tests green.
- **Regression:** 37 green, and the full run green (or every failure explained and rerun).
- **Screenshots** reviewed.
- **Real devices** are the user's to check: Android Chrome as an installed app, iPhone as a Home Screen app. Say so in the
  hand-over.
- **Git untouched.** Ask before `scripts/release-client.sh` or any deploy.

## Decisions made while building

Choices the plan did not settle (or where the code differed), each the option closest to the plan and to existing patterns.
- **Fixed height of the line under the switch:** location's `pref-summary-steady` (6em) was too short for the longest note (the
  refused / blocked text is five lines at 412 px), so a retry from blocked moved the page. The notification note adds
  `notify-note`: 7.6em below 600 px wide, 3.2em from 600 px, and neither while notifications are unavailable (nothing changes
  there, and an empty gap looked wrong). Regression NT.2 pins it at 412 px.
- **Wording not in the plan:** a failed show with `no-worker` reads "Couldn't show a notification: the app's background worker
  isn't running. Reload the page and try again." (`NotificationHelp.ShowFailure`); `error:<message>` shows the message.
- **Denied on load, switch off, no request this session** reads as "never tried" (grey, "Your browser will ask for permission"):
  the plan's table has no row for it, and the steps only matter once the user asks.
- **Page visibility:** `NotificationService.LoadAsync` calls `IPageVisibility.StartAsync()` itself (idempotent), so it does not
  depend on `HistorySync` having started it.
- **Settings layout details:** the footer (`notify-footer`) belongs to the first section (the switch); "Show message text" is its
  own section below it. `PrefAccordion` gained an optional `TestId` parameter for `settings-notifications`.
- **`#open=`:** `Index.razor` waits for `ChannelService.EnsureLoadedAsync()` before `OnOpenedAsync`, since an unknown channel
  opens nothing and the saved channels may not be loaded on a cold start. `OpenLink` reads only the fragment, not `?open=`.
- **JS:** `notifications.js` also exposes `unlisten()` (the interop calls it on disposal); `listen` replaces an earlier listener.
- **Events:** `DeleteAllAsync` raises only `AllRemoved`, not one `ConversationRemoved` per conversation.
- **App bar:** `.app-bar-status` no longer shrinks and its gap is 6 px, so pin, bell and node pill stay whole and the title
  ellipsizes at 360 px (estimated, not measured; checked at 412 and 1280 px in screenshots).
- **Docs:** the phase notes in `docs/history-plan.md` that said "Settings → History" now say "Connection → History".
- **Regression script:** the paced stream in NT.9 sends one message every `pace` ms (30-history-recovery's wrapper sends one per
  25 ms tick, too fast for the poll); `SHOTS_W=412|1280` makes 37 write screenshots to `run/shots-<width>/` (off by default).
- **Not covered by the browser run:** the 5-minute age guard (unit tests only: the relay clock cannot be faked in the page) and
  the no-window `openWindow` path (a dispatched tap cannot open a window; `OpenLinkTests` cover `#open=`).
