using System.Collections;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.RelayBroker.Broker;

/// <summary>
/// The filters one web session holds, counted, and with them the Direct channels it may publish in: a channel is held from the
/// subscription the relay accepted until its unsubscribe or the end of the connection (docs/conversation-modes-plan.md §5.4). Kept
/// in the session items, so nothing of it outlives the session.
/// </summary>
public sealed class WebSubscriptions
{
    private const string SessionKey = "relay-subscriptions";

    private readonly object _gate = new();
    private readonly HashSet<string> _filters = new(StringComparer.Ordinal);
    private int _channels;
    private int _certificateChecks;

    /// <summary>The session's own, made at its first use.</summary>
    public static WebSubscriptions Of(IDictionary sessionItems)
    {
        if (sessionItems[SessionKey] is WebSubscriptions held) return held;
        sessionItems[SessionKey] = held = new WebSubscriptions();
        return held;
    }

    /// <summary>Holds one more filter. False when the session holds as many filters, or Direct channels, as it may.</summary>
    public bool TryHold(string filter)
    {
        var isChannel = WebTopic.TryParseChannelFilter(filter, out _);
        lock (_gate)
        {
            if (_filters.Contains(filter)) return true;
            if (_filters.Count >= RelayGuards.MaxWebSubscriptions || (isChannel && _channels >= RelayProtocol.MaxWebChannels)) return false;
            _filters.Add(filter);
            if (isChannel) _channels++;
            return true;
        }
    }

    public void Release(string filter)
    {
        var isChannel = WebTopic.TryParseChannelFilter(filter, out _);
        lock (_gate)
            if (_filters.Remove(filter) && isChannel) _channels--;
    }

    /// <summary>Whether the session holds this Direct channel.</summary>
    public bool HoldsChannel(string channelId)
    {
        lock (_gate) return _filters.Contains(WebTopic.ChannelFilter(channelId));
    }

    /// <summary>Counts one certificate check. False once the connection has had <see cref="RelayGuards.MaxCertificateChecks"/>.</summary>
    public bool TryCountCertificateCheck()
    {
        lock (_gate)
        {
            if (_certificateChecks >= RelayGuards.MaxCertificateChecks) return false;
            _certificateChecks++;
            return true;
        }
    }
}
