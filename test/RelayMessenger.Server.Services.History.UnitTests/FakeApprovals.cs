using System.Collections.Concurrent;
using RelayMessenger.Server.Services.Common.Approvals;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

/// <summary>What an admin has approved, as Access answers it: one list for each service, the same instance until it changes.</summary>
internal sealed class FakeApprovals : IApprovals
{
    private readonly ConcurrentDictionary<string, IReadOnlyList<KeyedConversationId>> _approved = new();

    public IReadOnlyList<KeyedConversationId> Of(string what) => _approved.GetValueOrDefault(what, []);

    public void Add(string what, params KeyedConversationId[] sides) => _approved[what] = [.. Of(what).Union(sides)];

    public void Remove(string what, params KeyedConversationId[] sides) => _approved[what] = [.. Of(what).Except(sides)];

    public Task<bool> IsApprovedAsync(string what, KeyedConversationId conversation, CancellationToken ct = default) => Task.FromResult(Of(what).Contains(conversation));

    /// <summary>A channel's Direct side is in every approval of Access, so it is named also when a test approved the other side alone.</summary>
    public Task<IReadOnlyList<KeyedConversationId>> GetSidesAsync(string what, KeyedConversationId conversation, CancellationToken ct = default)
    {
        if (!Of(what).Contains(conversation)) return Task.FromResult<IReadOnlyList<KeyedConversationId>>([]);
        if (conversation.IsMessage) return Task.FromResult<IReadOnlyList<KeyedConversationId>>([conversation]);
        var direct = Chans.DirectSide(conversation);
        return Task.FromResult<IReadOnlyList<KeyedConversationId>>([direct, .. Of(what).Where(id => id is { IsMessage: false, ChannelId: null } && Chans.DirectSide(id) == direct)]);
    }

    public Task<IReadOnlyList<KeyedConversationId>> GetApprovedAsync(string what, CancellationToken ct = default) => Task.FromResult(Of(what));

    public Task<IReadOnlyList<KeyedConversationId>> GetApprovedMessagesAsync(string what, byte[] key, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<KeyedConversationId>>([.. Of(what).Where(c => c.IncludesKey(key))]);
}
