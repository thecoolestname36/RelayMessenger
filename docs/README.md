# Documentation

The [main README](../README.MD) says what RelayMessenger is, how to run it and how to configure it. This folder holds the rest.

**How it works**
- [architecture.md](architecture.md): the parts and what each one does.
- [login-flow.md](login-flow.md): how the web app, radios and Relay Services sign in, and who may do what.

**Design records**: why it was built this way. They describe the plan at the time; where they differ, the code and the pages above are right.
- [location-share-plan.md](location-share-plan.md): sending your location once in a DM, as a position report with a message naming you; and the date on a message from another day (planned).
  [location-share-build.md](location-share-build.md) splits the work into packages for an orchestrator and its workers.
- [reactions-plan.md](reactions-plan.md): emoji reactions to messages, as Meshtastic sends them, and quoted replies.
- [dm-confirmation-plan.md](dm-confirmation-plan.md): a DM says whether the other person's device got it, over the mesh and Direct (v3.2).
- [direct-delivery-plan.md](direct-delivery-plan.md): direct messages between two web apps on their own `web/` topics, to those two only (v3.1; v3.2 changed its status line and composer).
  [direct-delivery-build.md](direct-delivery-build.md) split the work into packages.
- [relay-services-plan.md](relay-services-plan.md): the split into the relay and Relay Services (v3.0).
- [store-plan.md](store-plan.md): the store, which keeps history across restarts of Relay Services (v3.0).
- [history-sync-plan.md](history-sync-plan.md), [history-switch-plan.md](history-switch-plan.md), [history-plan.md](history-plan.md): history before v3.0.
- [push-notifications-poc-plan.md](push-notifications-poc-plan.md): the first push service (v2.2).
- [archive/](archive/): older phase plans.
