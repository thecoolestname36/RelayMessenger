# Documentation

The [main README](../README.MD) says what RelayMessenger is, how to run it and how to configure it. This folder holds the rest.

**How it works**
- [architecture.md](architecture.md): the parts and what each one does.
- [history-link-plan.md](history-link-plan.md): from when a member is served a channel, by a time the server signed and the app keeps, and the channel links that give history. Built 2026-12-25, with the signed times since 2026-12-28.
- [login-flow.md](login-flow.md): how the web app, radios and the servers sign in, and who may do what.
- [conversation-modes-plan.md](conversation-modes-plan.md): nothing is broadcast unless the user asks. Unicast and multicast on `web/`, broadcast on `msh/`; in a channel each member chooses how they send; approvals per channel or message conversation; history in the store only. Built 2026-12-23.
  [approvals-contract.md](approvals-contract.md) holds the calls for it: the question the relay asks Relay Services, and how people ask an admin for Broadcast, notifications and history.
  [conversation-modes-runbook.md](conversation-modes-runbook.md) is how it was built with background workers, with the record of what was decided on the way.
- [start-up-plan.md](start-up-plan.md): how the web app starts, what was measured, and what was tried and left out. Built 2026-12-27.

**Design records**: why it was built this way. They describe the plan at the time; where they differ, the code and the pages above are right.
The history was squashed on 2026-12-21 into v0.1 and v0.2, so these pages name no older versions; a design record describes the plan at the time.
On 2026-12-28 the projects moved into `src/` and `test/`, and `RelayMessenger.Server.Relay` became `RelayMessenger.Server.RelayBroker`: these records keep the paths and the name they were written with.
- [dm-history-cursors-plan.md](dm-history-cursors-plan.md): A DM's history leaves the server once both sides have it: a cursor per reader, kept with the packets. Built by an Opus orchestrator with Sonnet workers for the web app and the regression scripts.
- [no-server-keys-plan.md](no-server-keys-plan.md): No key on any server (the sending web app marks a message for notifications), and History, Access, the hub and Push serve members only. Built by an Opus orchestrator with Sonnet workers; the plan is also its run book and record.
- [location-share-plan.md](location-share-plan.md): sending your location once in a DM, as a position report with a message naming you; and the date on a message from another day.
  [location-share-build.md](location-share-build.md) splits the work into packages for an orchestrator and its workers.
- [reactions-plan.md](reactions-plan.md): emoji reactions to messages, as Meshtastic sends them, and quoted replies.
- [dm-confirmation-plan.md](dm-confirmation-plan.md): a DM says whether the other person's device got it, over the mesh and Direct.
- [direct-delivery-plan.md](direct-delivery-plan.md): direct messages between two web apps on their own `web/` topics, to those two only.
  [direct-delivery-build.md](direct-delivery-build.md) split the work into packages.
- [relay-services-plan.md](relay-services-plan.md): the split into the relay and Relay Services.
- [store-plan.md](store-plan.md): the store, which keeps history across restarts of Relay Services.
- [history-sync-plan.md](history-sync-plan.md), [history-switch-plan.md](history-switch-plan.md), [history-plan.md](history-plan.md): history before Relay Services. The switch per device is gone.
- [push-notifications-poc-plan.md](push-notifications-poc-plan.md): the first push service.
- [archive/](archive/): older phase plans.
