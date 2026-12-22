using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.Push.Storage;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.Services;

/// <summary>
/// The typed <c>HttpClient</c> that sends Web Push (RFC 8291, VAPID RFC 8292), registered with <c>AddHttpClient</c> and a
/// handler that does not follow redirects. Forgets the endpoints the push services say are gone.
/// </summary>
public sealed class WebPushClient(HttpClient http, Vapid vapid, ISubscriptionRepository subscriptions, TimeProvider time, ILogger<WebPushClient> log,
    Microsoft.Extensions.Options.IOptions<Options.PushOptions>? options = null) : IWebPushClient
{
    public async Task<TimeSpan?> SendAsync(PushJob job, CancellationToken ct)
    {
        var host = "";
        try
        {
            var endpoint = job.To.Endpoint;
            if (!EndpointPolicy.IsAllowed(endpoint, options?.Value.ExtraEndpointOrigins)) return null; // a hand-edited store is not trusted either
            var uri = new Uri(endpoint);
            host = uri.Host;
            using var request = Request(uri, job);
            using var response = await http.SendAsync(request, ct);
            if (response.IsSuccessStatusCode) return null;
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                await subscriptions.DropEndpointAsync(endpoint, ct);
                return null;
            }
            log.LogWarning("Push to {Host} answered {Status}", host, (int)response.StatusCode);
            return response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500 ? RetryAfter(response) : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            log.LogWarning("Push to {Host} failed: {Message}", host, ex.Message);
            return ex is HttpRequestException or OperationCanceledException ? TimeSpan.Zero : null; // no connection, or no answer in time
        }
    }

    private TimeSpan RetryAfter(HttpResponseMessage response)
    {
        var asked = response.Headers.RetryAfter is { } r ? r.Delta ?? r.Date - time.GetUtcNow() : null;
        return asked > TimeSpan.Zero ? asked.Value : TimeSpan.Zero;
    }

    private HttpRequestMessage Request(Uri endpoint, PushJob job)
    {
        if (!WebPush.TryDecode(job.To.P256dh, WebPush.PublicKeyLength, out var key) || !WebPush.TryDecode(job.To.Auth, WebPush.AuthLength, out var auth))
            throw new InvalidOperationException("the stored subscription keys are unusable");
        var content = new ByteArrayContent(WebPush.Encrypt(ServicesJson.Serialize(job.Alert), key, auth));
        content.Headers.ContentType = new("application/octet-stream");
        content.Headers.ContentEncoding.Add("aes128gcm");
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = content };
        request.Headers.TryAddWithoutValidation("Authorization", vapid.Authorization($"{endpoint.Scheme}://{endpoint.Authority}"));
        request.Headers.TryAddWithoutValidation("TTL", "3600");
        request.Headers.TryAddWithoutValidation("Urgency", "high");
        request.Headers.TryAddWithoutValidation("Topic", Topic(job.Alert)); // a newer alert replaces an undelivered one
        return request;
    }

    /// <summary>The push <c>Topic</c> header: a short hash of kind and channel or sender (at most 32 base64url characters, RFC 8030): one notification per channel or sender.</summary>
    public static string Topic(PushAlert alert) => Topic(alert.Kind, alert.Channel ?? alert.From ?? "");

    public static string Topic(string kind, string subject)
        => Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(kind + "\n" + subject)).AsSpan(0, 24)); // 24 bytes: whole base64 groups
}
