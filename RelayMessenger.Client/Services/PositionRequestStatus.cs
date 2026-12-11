namespace RelayMessenger.Client.Services;

/// <summary>Where a position request to a node stands (what the node details show under "Request position").</summary>
public enum PositionRequestState
{
    /// <summary>Nothing asked yet (or the node answered and the message was cleared).</summary>
    None,
    /// <summary>Sent (or queued), waiting for the node.</summary>
    Requested,
    /// <summary>We know no channel to reach the node on: nothing was sent.</summary>
    NotHeardOnChannel,
    /// <summary>The node's recorded channel is no longer one of ours: nothing was sent.</summary>
    ChannelRemoved,
    /// <summary>The relay is not connected: nothing was queued.</summary>
    NotConnected,
    /// <summary>The node answered with a routing "no response" error.</summary>
    NoPositionReturned,
    /// <summary>Nothing came back within <see cref="MessageRouterService.NoReplyDelay"/>.</summary>
    NoReplyYet,
}

/// <param name="Channel">For <see cref="PositionRequestState.ChannelRemoved"/>: the removed channel's name.</param>
public sealed record PositionRequestStatus(PositionRequestState State, string? Channel = null)
{
    public static readonly PositionRequestStatus None = new(PositionRequestState.None);
}

/// <summary>The words for <see cref="PositionRequestStatus"/>, in one place so they are unit-tested.</summary>
public static class PositionRequestText
{
    /// <summary>The short inline message, or null when there is nothing to say.</summary>
    public static string? Message(PositionRequestStatus status) => status.State switch
    {
        PositionRequestState.Requested => "Requested",
        PositionRequestState.NotHeardOnChannel => "Not heard on a channel yet",
        PositionRequestState.ChannelRemoved => $"Last heard on {status.Channel}, which you've removed",
        PositionRequestState.NotConnected => "Not connected",
        PositionRequestState.NoPositionReturned => "No position returned",
        PositionRequestState.NoReplyYet => "No reply yet",
        _ => null,
    };

    /// <summary>True for a message that says the request did not work out (shown as an error); "Requested" is only waiting.</summary>
    public static bool IsProblem(PositionRequestStatus status)
        => status.State is not (PositionRequestState.None or PositionRequestState.Requested);

    /// <summary>True when nothing was sent because the request could not be made (so a user-info request fails the same way).</summary>
    public static bool NotSent(PositionRequestStatus status)
        => status.State is PositionRequestState.NotHeardOnChannel or PositionRequestState.ChannelRemoved or PositionRequestState.NotConnected;
}
