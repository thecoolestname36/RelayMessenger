using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Relay.Broker;
using RelayMessenger.Server.Relay.Settings;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Relay.Approval;

/// <summary>
/// Asks Relay Services over HTTP (<see cref="BroadcastCheck"/>, docs/approvals-contract.md §3). The only code in the relay that calls
/// another server, and it calls it for this alone. Registered only when <c>Approval:Url</c> is set.
/// <para>
/// Only a 200 that says <c>allowed</c>, whole and within <see cref="AnswerTimeout"/>, is an answer. Everything else is none, settings that
/// cannot work included: a wrong address or key never turns this relay into a relay alone, it stops every broadcast of a web app. Nothing
/// is kept between two questions, and nothing is thrown.
/// </para>
/// </summary>
public sealed class HttpBroadcastApproval : IBroadcastApproval, IDisposable
{
    /// <summary>For the whole question, to the last byte of the answer. The web app takes a relay that is silent for 5 s for dead.</summary>
    public static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(2);

    /// <summary>One more question than this counts as not answered.</summary>
    public const int MaxOpenQuestions = 64;

    /// <summary>Questions without an answer are logged once in this time, with their number.</summary>
    internal static readonly TimeSpan LogInterval = TimeSpan.FromMinutes(1);

    private const int MaxAnswerLength = 1_024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly HttpClient _http;
    private readonly Uri? _address; // null: the settings cannot work
    private readonly TimeSpan _answerTimeout;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private int _open;

    private readonly object _logGate = new();
    private int _unanswered;
    private long? _loggedAt;
    private bool _saidUnanswered;

    public HttpBroadcastApproval(IOptions<ApprovalOptions> options, TimeProvider time, ILogger<HttpBroadcastApproval> logger)
        : this(options.Value, time, logger, AnswerTimeout) { }

    internal HttpBroadcastApproval(ApprovalOptions options, TimeProvider time, ILogger logger, TimeSpan answerTimeout)
    {
        _time = time;
        _logger = logger;
        _answerTimeout = answerTimeout;
        // The question goes to the address in the settings and nowhere else: no redirect, no proxy.
        _http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectTimeout = answerTimeout, // the next question makes a new attempt and does not wait for one that hangs
            MaxResponseHeadersLength = 8, // KB
            PooledConnectionLifetime = TimeSpan.FromMinutes(5), // a changed DNS entry is seen
        })
        {
            Timeout = Timeout.InfiniteTimeSpan, // each question has its own, which covers the answer's body too
            MaxResponseContentBufferSize = MaxAnswerLength,
        };

        // Never log the values: a key may have been put in the wrong place.
        if (!TryReadOrigin(options.Url, out var origin))
            _logger.LogError("Approval:Url is set, but is not the origin of Relay Services (http://host:port): it can answer nothing, so every broadcast of a web app is refused. Radios go on.");
        else if (string.IsNullOrEmpty(options.Key) || !options.Key.All(c => c is > ' ' and <= '~'))
            _logger.LogError("Approval:Key is missing or has characters no HTTP header takes: Relay Services can answer nothing, so every broadcast of a web app is refused. Radios go on.");
        else
        {
            _address = new Uri(origin, BroadcastCheck.Route);
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.Key);
        }
    }

    public Task<BroadcastVerdict> ForChannelAsync(string channel, byte hash, CancellationToken cancellationToken)
        => AskAsync(new BroadcastQuestion(Channel: channel, Hash: hash), cancellationToken);

    public Task<BroadcastVerdict> ForMessageAsync(ReadOnlyMemory<byte> provenKey, uint to, CancellationToken cancellationToken)
        => AskAsync(new BroadcastQuestion(From: Convert.ToHexStringLower(provenKey.Span), To: "!" + to.ToString("x8", CultureInfo.InvariantCulture)), cancellationToken);

    private async Task<BroadcastVerdict> AskAsync(BroadcastQuestion question, CancellationToken cancellationToken)
    {
        if (_address is null) return Unanswered("the settings of Approval cannot work");
        try
        {
            if (Interlocked.Increment(ref _open) > MaxOpenQuestions) return Unanswered($"{MaxOpenQuestions} questions are open");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(_answerTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Post, _address) { Content = JsonContent.Create(question, options: Json) };
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, limit.Token);
            if (response.StatusCode == HttpStatusCode.Unauthorized) return Unanswered("status 401: Approval:Key is not the key it expects");
            if (response.StatusCode != HttpStatusCode.OK) return Unanswered($"status {(int)response.StatusCode}");
            var answer = JsonSerializer.Deserialize<BroadcastAnswer>(await response.Content.ReadAsByteArrayAsync(limit.Token), Json);
            if (answer?.Allowed is not { } allowed) return Unanswered("the answer does not say whether it is allowed");
            Answered();
            return allowed ? BroadcastVerdict.Allowed : BroadcastVerdict.NotApproved;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return BroadcastVerdict.NoAnswer; } // the client is gone, and Relay Services is not to blame
        catch (OperationCanceledException) { return Unanswered($"nothing within {_answerTimeout.TotalSeconds:0.#} s"); }
        catch (JsonException) { return Unanswered("the answer cannot be read"); }
        catch (Exception ex) { return Unanswered(ex.Message); }
        finally { Interlocked.Decrement(ref _open); }
    }

    private BroadcastVerdict Unanswered(string why)
    {
        int count;
        lock (_logGate)
        {
            _unanswered++;
            if (_loggedAt is { } last && _time.GetElapsedTime(last) < LogInterval) return BroadcastVerdict.NoAnswer;
            _loggedAt = _time.GetTimestamp();
            _saidUnanswered = true;
            (count, _unanswered) = (_unanswered, 0);
        }
        _logger.LogError("Relay Services gave no answer whether a web app may broadcast ({Why}), so it may not. Questions without an answer since the last such line: {Count}. Radios and web/ go on.", why, count);
        return BroadcastVerdict.NoAnswer;
    }

    private void Answered()
    {
        lock (_logGate)
        {
            if (!_saidUnanswered) return;
            _saidUnanswered = false;
        }
        _logger.LogInformation("Relay Services answers again whether a web app may broadcast.");
    }

    /// <summary>An origin only: with a path, a query or a login in it, it is not what the setting asks for.</summary>
    private static bool TryReadOrigin(string? url, out Uri origin)
        => Uri.TryCreate(url, UriKind.Absolute, out origin!) && (origin.Scheme == Uri.UriSchemeHttp || origin.Scheme == Uri.UriSchemeHttps)
           && origin.Host.Length > 0 && origin.PathAndQuery == "/" && origin.Fragment.Length == 0 && origin.UserInfo.Length == 0;

    public void Dispose() => _http.Dispose();
}
