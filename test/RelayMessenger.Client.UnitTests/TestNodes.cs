using RelayMessenger.Client.Services;

namespace RelayMessenger.Client.UnitTests;

internal static class TestNodes
{
    /// <summary>One node of <see cref="NodeService.GetPositionSources"/>; null when it has no position.</summary>
    public static PositionSource? GetPositionSource(this NodeService nodes, uint node)
        => nodes.GetPositionSources().TryGetValue(node, out var source) ? source : null;
}
