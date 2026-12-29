namespace RelayMessenger.Server.Services.Push.Services;

/// <summary>Sends one push to one browser endpoint.</summary>
public interface IWebPushClient
{
    /// <summary>
    /// Null when the push is done with (delivered, or no use trying again); else how long the push service asks us to wait
    /// before the next try, zero when it did not say.
    /// </summary>
    Task<TimeSpan?> SendAsync(PushJob job, CancellationToken ct);
}
