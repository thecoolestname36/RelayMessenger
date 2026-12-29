using RelayMessenger.Server.Services.Push.Storage;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.Services;

/// <summary>One push to send: the registration and what it carries (never text).</summary>
/// <param name="At">When it was queued first, a <see cref="TimeProvider.GetTimestamp"/>.</param>
/// <param name="Attempt">1 for the first try.</param>
public sealed record PushJob(Subscription To, PushAlert Alert, long At, int Attempt = 1);
