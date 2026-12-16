using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.Services;

/// <summary>Why a service refused: an HTTP status, a <see cref="ServicesErrors"/> code and a short text (never a key).</summary>
public sealed record PushFailure(int Status, string Code, string Detail)
{
    public static PushFailure BadRequest(string detail) => new(400, ServicesErrors.BadRequest, detail);
    public static PushFailure WrongKey(string detail) => new(400, ServicesErrors.WrongKey, detail);
    public static PushFailure ChallengeExpired() => new(401, ServicesErrors.ChallengeExpired, "The challenge is unknown or expired; take a new one.");
    public static PushFailure Forbidden(string detail) => new(403, ServicesErrors.Forbidden, detail);
    public static PushFailure Keyless() => new(409, ServicesErrors.Keyless, "A channel with no encryption has no notifications.");
    public static PushFailure NotKept() => new(409, ServicesErrors.NotKept, "Keep the channel's history first.");
    public static PushFailure Busy(string detail) => new(429, ServicesErrors.Busy, detail);
    public static PushFailure NotReady() => new(503, ServicesErrors.NotReady, "History is disabled, so notifications are not offered.");
}
