using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.Services;

/// <summary>Browser registrations and what is push-enabled for them (docs/relay-services-plan.md §2 Push).</summary>
public interface ISubscriptionService
{
    /// <summary>Replaces the whole registration of the endpoint for <paramref name="key"/> (the token's identity key, base64).</summary>
    Task<PushResult<PushStatesResponse>> RegisterAsync(PushRegistration registration, string key, CancellationToken ct = default);

    /// <summary>What <see cref="RegisterAsync"/> would answer, registering nothing.</summary>
    Task<PushResult<PushStatesResponse>> CheckAsync(PushCheckBody body, string key, CancellationToken ct = default);

    Task UnsubscribeAsync(string key, string endpoint, CancellationToken ct = default);
}
