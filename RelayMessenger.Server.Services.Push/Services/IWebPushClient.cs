namespace RelayMessenger.Server.Services.Push.Services;

/// <summary>Sends one push to one browser endpoint.</summary>
public interface IWebPushClient
{
    Task SendAsync(PushJob job, CancellationToken ct);
}
