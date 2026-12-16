using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Challenges;

/// <summary>
/// Stateless identity challenges, valid one minute (from the push POC's <c>Challenges</c>): the id carries its expiry and an
/// HMAC under a per-process secret, and the one-time key and nonce are derived from it. Used by <c>/auth/token</c>, Push's
/// channel proofs and sealed PSK uploads. A restart voids every id.
/// </summary>
public interface IIdentityChallenges
{
    ChallengeResponse Create();

    /// <summary>The challenge of an id this process made and that has not expired; else null.</summary>
    OpenedChallenge? Open(string? id);
}
