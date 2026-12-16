using RelayMessenger.Server.Services.Push.Storage;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.Services;

/// <summary>One push to send: the registration and what it carries (never text).</summary>
public sealed record PushJob(Subscription To, PushAlert Alert);
