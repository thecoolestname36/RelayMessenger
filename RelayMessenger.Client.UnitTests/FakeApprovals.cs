using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.UnitTests;

/// <summary>An admin's answers, set by the test: Broadcast by conversation, nobody has said anything at first (<see cref="ApprovalState.Unknown"/>).</summary>
internal sealed class FakeApprovals : IApprovalStates
{
    private readonly Dictionary<ConversationKey, (ApprovalState State, int? Number)> _broadcast = new();

    /// <summary>Every request made, in order.</summary>
    public List<(string What, ConversationKey Conversation, int? Number)> Asked { get; } = [];

    /// <summary>What a request brings: <see cref="ApprovalState.Approved"/> for an admin's own.</summary>
    public ApprovalState AnswerTo { get; set; } = ApprovalState.Pending;

    /// <summary>Set: asking fails with it.</summary>
    public Exception? Fails { get; set; }

    public event Action? Changed;

    public ApprovalState Get(string what, ConversationKey conversation)
    {
        lock (_broadcast) return what == ApprovalKinds.Broadcast && _broadcast.TryGetValue(conversation, out var b) ? b.State : ApprovalState.Unknown;
    }

    public int? NumberOf(ConversationKey channel)
    {
        lock (_broadcast) return _broadcast.TryGetValue(channel, out var b) && b.State == ApprovalState.Approved ? b.Number : null;
    }

    public void Set(ConversationKey conversation, ApprovalState state, int? number = null)
    {
        lock (_broadcast) _broadcast[conversation] = (state, number);
        Changed?.Invoke();
    }

    public void Set(string channel, ApprovalState state, int? number = null) => Set(ConversationKey.ForChannel(channel), state, number);

    public Task AskAsync(string what, ConversationKey conversation, int? number = null, CancellationToken ct = default)
    {
        if (Fails is { } ex) return Task.FromException(ex);
        Asked.Add((what, conversation, number));
        Set(conversation, AnswerTo, number);
        return Task.CompletedTask;
    }
}
