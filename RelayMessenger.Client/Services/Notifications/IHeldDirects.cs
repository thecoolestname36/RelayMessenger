namespace RelayMessenger.Client.Services.Notifications;

/// <summary>
/// DMs the app holds because the sender's key is not known yet (docs/relay-services-plan.md §3, "A DM that cannot be read
/// yet"): the thread shows "Waiting for their node info" instead of nothing, and the app asks the sender once
/// (<c>RequestUserInfoAsync</c>, a new live packet). Implemented by the router (package F); the thread view (wave 4) reads it.
/// </summary>
public interface IHeldDirects
{
    /// <summary>At least one DM from <paramref name="peerNode"/> waits for its node info.</summary>
    bool IsWaitingForNodeInfo(uint peerNode);

    event Action? Changed;
}
