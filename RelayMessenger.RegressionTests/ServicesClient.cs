using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Meshtastic.Crypto;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.RegressionTests;

/// <summary>
/// A client of a LOCAL test Relay Services over REST: proves an identity (<c>/auth/challenge</c> then <c>/auth/token</c> with
/// <see cref="RelayIdentityProof.Answer"/>), then calls routes with the bearer token. The address is <c>SERVICES_URL</c>, else
/// <c>http://127.0.0.1:$SERVICES_PORT</c> (default 5100); like the fake radio it refuses a host that is not loopback.
/// </summary>
internal sealed class ServicesClient : IDisposable
{
    private readonly HttpClient _http;

    private ServicesClient(HttpClient http, string publicKey, TokenResponse token)
    {
        _http = http;
        PublicKey = publicKey;
        Token = token;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
    }

    public string PublicKey { get; }
    public TokenResponse Token { get; }
    public byte[] PublicKeyBytes => Convert.FromBase64String(PublicKey);

    /// <summary>The last refusal as printed: <c>HTTP N</c>, with the error's code and, for <c>side-taken</c>, the side that is there.</summary>
    public string Refusal { get; private set; } = "";

    public static Uri Endpoint()
    {
        var text = Environment.GetEnvironmentVariable("SERVICES_URL") ?? $"http://127.0.0.1:{Environment.GetEnvironmentVariable("SERVICES_PORT") ?? "5100"}";
        var uri = new Uri(text);
        var loopback = uri.Host == "localhost" || (IPAddress.TryParse(uri.Host, out var ip) && IPAddress.IsLoopback(ip));
        if (!loopback) throw new InvalidOperationException($"SERVICES_URL host {uri.Host} is not a loopback address: this tool only talks to a local test Services.");
        return uri;
    }

    /// <summary>Proves the identity of <paramref name="privateKey"/> and returns a client holding its token.</summary>
    public static async Task<ServicesClient> ConnectAsync(byte[] privateKey)
    {
        var http = new HttpClient { BaseAddress = Endpoint(), Timeout = TimeSpan.FromSeconds(30) };
        var publicKey = Convert.ToBase64String(PKIEncryption.GetPublicKeyFromPrivateKey(privateKey));
        var challenge = await FetchChallengeAsync(http);
        var answer = RelayIdentityProof.Answer(RelayIdentityProof.LoginTo.Services, privateKey, Convert.FromBase64String(challenge.Challenge), challenge.Id)
            ?? throw new InvalidOperationException("The challenge could not be answered.");
        var response = await http.PostAsJsonAsync(ServicesRoutes.AuthToken,
            new TokenRequest(publicKey, challenge.Id, Convert.ToBase64String(answer)), ServicesJson.Options);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"/auth/token: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        var token = ServicesJson.Deserialize<TokenResponse>(await response.Content.ReadAsByteArrayAsync()) ?? throw new InvalidOperationException("Unreadable token.");
        return new ServicesClient(http, publicKey, token);
    }

    private static async Task<ChallengeResponse> FetchChallengeAsync(HttpClient http)
    {
        var bytes = await http.GetByteArrayAsync(ServicesRoutes.AuthChallenge);
        return ServicesJson.Deserialize<ChallengeResponse>(bytes) ?? throw new InvalidOperationException("Unreadable challenge.");
    }

    public async Task<(HttpStatusCode Status, T? Body)> SendAsync<T>(HttpMethod method, string route, object? body = null) where T : class
    {
        using var request = new HttpRequestMessage(method, route);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(SerializeBody(body));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        using var response = await _http.SendAsync(request);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        if (!response.IsSuccessStatusCode) Refusal = Describe(response.StatusCode, bytes);
        return (response.StatusCode, response.IsSuccessStatusCode ? ServicesJson.Deserialize<T>(bytes) : null);
    }

    private static string Describe(HttpStatusCode status, byte[] body)
    {
        var text = $"HTTP {(int)status}";
        if (body.Length == 0) return text;
        try
        {
            using var problem = JsonDocument.Parse(body);
            foreach (var member in new[] { ServicesErrors.CodeExtension, ServicesErrors.SideExtension })
                if (problem.RootElement.TryGetProperty(member, out var value)) text += " " + value.GetString();
        }
        catch (JsonException) { } // not a ProblemDetails: the status says enough
        return text;
    }

    public Task<(HttpStatusCode Status, T? Body)> GetAsync<T>(string route) where T : class => SendAsync<T>(HttpMethod.Get, route);
    public Task<(HttpStatusCode Status, T? Body)> PostAsync<T>(string route, object? body) where T : class => SendAsync<T>(HttpMethod.Post, route, body);

    private static byte[] SerializeBody(object body) => body switch
    {
        ApprovalRequestBody b => ServicesJson.Serialize(b),
        ApprovalStatusRequest b => ServicesJson.Serialize(b),
        ApprovalBody b => ServicesJson.Serialize(b),
        HistorySyncRequest b => ServicesJson.Serialize(b),
        HistoryPageRequest b => ServicesJson.Serialize(b),
        HistoryLinkRequest b => ServicesJson.Serialize(b),
        PushRegistration b => ServicesJson.Serialize(b),
        _ => throw new ArgumentException("Unsupported body type " + body.GetType().Name),
    };

    public void Dispose() => _http.Dispose();
}
