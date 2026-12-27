using RelayMessenger.Server.Services.Access.Storage;
using RelayMessenger.Server.Services.Common.Approvals;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Services;

/// <summary>
/// What is approved, answered from the saved answers alone and from memory: for the other modules (<see cref="IApprovals"/>) and for the
/// relay, which asks for every packet a web app sends on <c>msh/</c>. It knows the repository and nothing else, so an answer never waits
/// for a relay connection, a module or the store.
/// </summary>
internal sealed class ApprovalBook(IApprovalRepository repository) : IApprovals, IBroadcastAnswers
{
    private readonly Lock _gate = new();
    private SavedAnswers? _answers;

    /// <summary>The state now.</summary>
    public async Task<SavedAnswers> GetAsync(CancellationToken ct = default)
    {
        var decisions = await repository.GetAsync(ct);
        lock (_gate)
        {
            if (_answers is null || !ReferenceEquals(_answers.Decisions, decisions)) _answers = new SavedAnswers(decisions);
            return _answers;
        }
    }

    public Task SaveAsync(IReadOnlyList<Decision> decisions, CancellationToken ct = default) => repository.SaveAsync(decisions, ct);

    public async Task<bool> IsApprovedAsync(string what, KeyedConversationId conversation, CancellationToken ct = default)
        => (await GetAsync(ct)).ApprovalOf(what, conversation) is not null;

    public async Task<IReadOnlyList<KeyedConversationId>> GetSidesAsync(string what, KeyedConversationId conversation, CancellationToken ct = default)
        => (await GetAsync(ct)).ApprovalOf(what, conversation)?.Sides ?? [];

    public async Task<IReadOnlyList<KeyedConversationId>> GetApprovedAsync(string what, CancellationToken ct = default)
        => (await GetAsync(ct)).Approved(what);

    public async Task<IReadOnlyList<KeyedConversationId>> GetApprovedMessagesAsync(string what, byte[] key, CancellationToken ct = default)
        => [.. (await GetAsync(ct)).Approved(what).Where(id => id.IncludesKey(key))];

    /// <summary>
    /// The answer to the relay's question (<see cref="BroadcastQuestion"/>); null for one that is not exactly one of its two forms, which
    /// is no answer.
    /// </summary>
    public async Task<bool?> MayBroadcastAsync(BroadcastQuestion question, CancellationToken ct = default)
    {
        switch (question)
        {
            case { Channel: { } channel, Hash: >= byte.MinValue and <= byte.MaxValue and var hash, From: null, To: null }:
                return (await GetAsync(ct)).MayBroadcast(channel, (byte)hash);
            case { From: { } fromText, To: { } toText, Channel: null, Hash: null } when TryReadKey(fromText, out var from) && PeerNode.TryReadNode(toText, out var to):
                return (await GetAsync(ct)).MayBroadcast(from, to);
            default:
                return null;
        }
    }

    private static bool TryReadKey(string text, out byte[] key)
    {
        key = new byte[RelayIdentityProof.KeyLength];
        return text.Length == 2 * key.Length && Convert.FromHexString(text, key, out _, out _) == System.Buffers.OperationStatus.Done;
    }
}
