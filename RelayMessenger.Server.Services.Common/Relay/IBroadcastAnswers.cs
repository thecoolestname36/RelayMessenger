using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.Common.Relay;

/// <summary>Who answers the relay's question (<see cref="RelayConnectionExtensions.AddRelayQuestions{TAnswers}"/>).</summary>
public interface IBroadcastAnswers
{
    /// <summary>May this packet of a web app be on <c>msh/</c>? A yes puts it on the air. Null for a question that is not exactly one of its two forms: no answer.</summary>
    Task<bool?> MayBroadcastAsync(BroadcastQuestion question, CancellationToken ct = default);
}
