using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.Services;

/// <summary>Why a service refused: an HTTP status, a <see cref="ServicesErrors"/> code and a short text (never a key).</summary>
public sealed record PushFailure(int Status, string Code, string Detail)
{
    public static PushFailure BadRequest(string detail) => new(400, ServicesErrors.BadRequest, detail);
    public static PushFailure WrongKey(string detail) => new(400, ServicesErrors.WrongKey, detail);
    public static PushFailure Keyless() => new(409, ServicesErrors.Keyless, "A channel with no encryption has no notifications.");
    public static PushFailure Busy() => new(429, ServicesErrors.Busy, "Too many devices are registered here.");
}
