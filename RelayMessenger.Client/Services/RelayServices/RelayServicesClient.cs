using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Options;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services.RelayServices;

/// <summary>
/// The client side of Relay Services (docs/relay-services-plan.md §3): the identity token (proved with
/// <c>/auth/challenge</c> + <c>/auth/token</c>, again on expiry, a key change or any 401), REST with
/// <see cref="ServicesJson.Options"/>, and the hub. Never throws for a failure: every call is a <see cref="ServicesResult"/>
/// (status 0 = unreachable). Nothing here touches MQTT.
/// </summary>
public sealed class RelayServicesClient : IRelayServicesClient, IDisposable
{
    /// <summary>
    /// The longest Services may stay silent in a call: until they answer, and then between two pieces of the answer. Not a limit
    /// on the whole call, so a slow link that keeps delivering a large answer gets it. Tests shorten it.
    /// </summary>
    internal TimeSpan SilenceTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>A hub that did not last this long is not started again at once.</summary>
    internal TimeSpan StableHub { get; set; } = TimeSpan.FromSeconds(30);

    // Refresh a token this long before it would expire.
    private static readonly TimeSpan TokenMargin = TimeSpan.FromMinutes(1);

    private readonly HttpClient _http;
    private readonly string _url;
    private readonly MeshIdentityService _identity;
    private readonly ILogger _logger;
    private readonly Func<Func<Task<string?>>, IServicesHubLink> _hubFactory;
    private readonly Func<DateTime> _clock;
    private readonly CancellationTokenSource _cts = new();

    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private string? _token;
    private DateTime _tokenUntil;
    private byte[]? _tokenKey;

    private readonly object _lock = new();
    private IServicesHubLink? _hub;
    private Task? _start;
    private bool _connecting;  // ConnectAsync is running
    private bool _hubLost;     // the hub closed for good: Reconnected is raised once another is up
    private DateTime _hubSince;
    private int _shortHubs;    // hubs in a row that closed soon after they started
    private int _identities;   // counts key changes: an answer about the key before is ignored
    private ConversationProof[] _watched = [];
    private bool _reachable;
    private bool _failed;      // the last call or start could not reach Services (Offline rather than Connecting)
    private bool _manual;      // a reconnect the user asked for is under way (Connecting until it ends)
    private CancellationTokenSource? _wake; // cuts the retry wait short (ReconnectAsync)
    private bool _wasUnreachable;
    private string _access = ServicesAccess.Anonymous;
    private bool _disposed;
    private readonly ILaterLibraries? _libraries;

    /// <summary>The wait before the n-th retry while Services is unreachable, or while every hub closes at once. Tests shorten it.</summary>
    internal Func<int, TimeSpan> RetryDelay { get; set; } = n => Backoff.Spread(TimeSpan.FromSeconds(Math.Min(60, 3 * n * n)));

    public RelayServicesClient(HttpClient http, IOptions<RelayServicesOptions> options, MeshIdentityService identity,
        ILaterLibraries libraries, ILogger<RelayServicesClient>? logger = null)
        : this(http, options.Value.Url, identity, logger, null, null, libraries) { }

    internal RelayServicesClient(HttpClient http, string url, MeshIdentityService identity, ILogger? logger,
        Func<Func<Task<string?>>, IServicesHubLink>? hubFactory, Func<DateTime>? clock, ILaterLibraries? libraries = null)
    {
        _libraries = libraries;
        _http = http;
        _url = (url ?? "").Trim().TrimEnd('/');
        _identity = identity;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        _hubFactory = hubFactory ?? (token => new SignalRServicesHubLink(_url, token));
        _clock = clock ?? (() => DateTime.UtcNow);
        _identity.OnIdentityChanged += OnIdentityChanged;
    }

    public bool IsAvailable => _url.Length > 0;
    public bool IsReachable { get { lock (_lock) return _reachable; } }
    public ServicesState State { get { lock (_lock) return StateLocked(); } }
    public string Address => Uri.TryCreate(_url, UriKind.Absolute, out var uri) ? (uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}") : _url;

    // One state for every way Services can be there or missing (the lock is held).
    private ServicesState StateLocked()
        => !IsAvailable ? ServicesState.NotSetUp
            : _manual ? ServicesState.Connecting
            : _reachable ? ServicesState.Connected
            : _failed ? ServicesState.Offline
            : ServicesState.Connecting;
    public string Access { get { lock (_lock) return _access; } }

    public event Action? OnChanged;
    public event Action<ApprovalNews>? ApprovalChanged;
    public event Action<int>? AdminChanged;
    public event Action<string>? StatusChanged;
    public event Action? Reconnected;

    // ---- Start ----

    public Task StartAsync(CancellationToken ct = default)
    {
        if (!IsAvailable || _disposed) return Task.CompletedTask;
        lock (_lock)
        {
            if (_start is not null) return _start;
            _connecting = true;
            return _start = ConnectAsync();
        }
    }

    // Something was lost (Services unreachable, the hub gone, another key): connects again, unless that is under way already.
    private void ConnectAgain()
    {
        lock (_lock)
        {
            if (_start is null || _connecting || _disposed) return;
            _connecting = true;
        }
        _ = ConnectAsync();
    }

    // Reads /access/me and starts the hub, and tries again until both are there. A reconnect the user asked for ends with the
    // attempt it started (Connecting until then), and cuts a wait short. Hubs that keep closing are waited out like failures.
    private async Task ConnectAsync()
    {
        int attempt;
        lock (_lock) attempt = _shortHubs;
        if (attempt > 0 && !await WaitAsync(attempt).ConfigureAwait(false)) attempt = 0;
        while (!_cts.IsCancellationRequested)
        {
            var ok = await RefreshAccessAsync().ConfigureAwait(false) && await StartHubAsync().ConfigureAwait(false);
            bool done, changed;
            lock (_lock)
            {
                var before = StateLocked();
                done = ok && _reachable && _hub is not null;
                if (done) _connecting = false;
                else if (!_reachable) _failed = true; // reached nothing this time (a start that never answered is Offline now)
                _manual = false;
                changed = StateLocked() != before;
            }
            if (changed) OnChanged?.Invoke();
            if (done) return;
            if (!await WaitAsync(++attempt).ConfigureAwait(false)) attempt = 0; // the user asked: from the start again after that
        }
    }

    // Waits before a retry. False when the user's Reconnect cut it short.
    private async Task<bool> WaitAsync(int attempt)
    {
        using var wake = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        lock (_lock) _wake = wake;
        try { await Task.Delay(RetryDelay(attempt), wake.Token).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) { return false; }
        finally { lock (_lock) { if (_wake == wake) _wake = null; } }
    }

    public Task ReconnectAsync()
    {
        if (!IsAvailable || _disposed) return Task.CompletedTask;
        IServicesHubLink? hub;
        CancellationTokenSource? wake;
        bool started;
        lock (_lock)
        {
            started = _start is not null;
            _manual = true;
            _token = null; // proved again on the way
            hub = _hub;
            _hub = null;
            if (hub is not null) _hubLost = true; // the new hub raises Reconnected, so everything is fetched again
            wake = _wake;
        }
        OnChanged?.Invoke();
        if (hub is not null) _ = hub.DisposeAsync().AsTask();
        if (!started) return StartAsync();
        if (wake is not null)
        {
            try { wake.Cancel(); } catch (ObjectDisposedException) { } // the wait just ended by itself: the loop tries anyway
            return Task.CompletedTask;
        }
        ConnectAgain(); // connected: run the connect sequence now (nothing when an attempt is already running: it ends the reconnect)
        return Task.CompletedTask;
    }

    private async Task<bool> StartHubAsync()
    {
        if (_libraries is not null) await _libraries.LoadAsync().ConfigureAwait(false); // SignalR
        IServicesHubLink hub;
        lock (_lock)
        {
            if (_hub is not null) return true;
            hub = _hub = _hubFactory(() => GetTokenAsync(_cts.Token));
        }
        // A hub that was replaced says nothing any more.
        hub.ApprovalChanged += n => { if (IsCurrent(hub)) ApprovalChanged?.Invoke(n); };
        hub.AdminChanged += n => { if (IsCurrent(hub)) AdminChanged?.Invoke(n); };
        hub.StatusChanged += c => { if (IsCurrent(hub)) StatusChanged?.Invoke(c); };
        hub.Reconnected += () => { if (IsCurrent(hub)) _ = OnHubReconnectedAsync(); };
        hub.Closed += () => OnHubClosed(hub);
        try
        {
            await hub.StartAsync(_cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException) _logger.LogDebug(ex, "The Relay Services hub did not start");
            lock (_lock) { if (_hub == hub) _hub = null; }
            await hub.DisposeAsync().ConfigureAwait(false);
            return false;
        }
        bool lost;
        lock (_lock)
        {
            if (_hub != hub) return false; // replaced while it started (it was disposed then)
            _hubSince = _clock();
            lost = _hubLost;
            _hubLost = false;
        }
        await SendWatchAsync().ConfigureAwait(false);
        if (lost) Reconnected?.Invoke(); // what it would have told us meanwhile is fetched again
        return true;
    }

    private bool IsCurrent(IServicesHubLink hub) { lock (_lock) return _hub == hub; }

    // The hub reconnects by itself for less than a minute, then gives up for good.
    private void OnHubClosed(IServicesHubLink hub)
    {
        lock (_lock)
        {
            if (_hub != hub || _disposed) return;
            _hub = null;
            _hubLost = true;
            _shortHubs = _clock() - _hubSince < StableHub ? _shortHubs + 1 : 0;
        }
        _ = hub.DisposeAsync().AsTask();
        ConnectAgain();
    }

    private async Task OnHubReconnectedAsync()
    {
        await SendWatchAsync().ConfigureAwait(false);
        await RefreshAccessAsync().ConfigureAwait(false);
        SetReachable(true);
        Reconnected?.Invoke();
    }

    // ---- Access ----

    private async Task<bool> RefreshAccessAsync()
    {
        int identity;
        lock (_lock) identity = _identities;
        var r = await SendAsync<AccessMeResponse>(HttpMethod.Get, ServicesRoutes.AccessMe, ct: _cts.Token).ConfigureAwait(false);
        if (r.Value is not { } me) return !r.Unreachable;
        var changed = false;
        lock (_lock)
        {
            if (identity != _identities) return true;
            changed = _access != me.Access;
            _access = me.Access;
        }
        if (changed) OnChanged?.Invoke();
        return true;
    }

    private void OnIdentityChanged()
    {
        // A new key proves again, and what we knew about the old one is gone; the hub too, since its groups are the old key's.
        IServicesHubLink? hub;
        lock (_lock)
        {
            _identities++;
            _token = null;
            _access = ServicesAccess.Anonymous;
            hub = _hub;
            _hub = null;
        }
        if (hub is not null) _ = hub.DisposeAsync().AsTask();
        OnChanged?.Invoke();
        ConnectAgain();
    }

    // ---- Hub ----

    public async Task WatchAsync(IReadOnlyCollection<ConversationProof> conversations, CancellationToken ct = default)
    {
        lock (_lock) { _watched = conversations.Take(ServicesLimits.MaxConversations).ToArray(); }
        await SendWatchAsync(ct).ConfigureAwait(false);
    }

    private async Task SendWatchAsync(CancellationToken ct = default)
    {
        IServicesHubLink? hub;
        ConversationProof[] watched;
        lock (_lock) { hub = _hub; watched = _watched; }
        if (hub is not { IsConnected: true }) return;
        try { await hub.WatchAsync(watched, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Watch failed"); }
    }

    // ---- Token ----

    public async Task<string?> GetTokenAsync(CancellationToken ct = default)
    {
        if (!IsAvailable) return null;
        await _tokenGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var me = await _identity.GetAsync(ct).ConfigureAwait(false);
            if (_token is not null && _clock() < _tokenUntil && _tokenKey is { } k && k.AsSpan().SequenceEqual(me.PublicKey)) return _token;
            _token = null;
            var challenge = await GetChallengeAsync(ct).ConfigureAwait(false);
            if (challenge is null) return null;
            byte[] bytes;
            try { bytes = Convert.FromBase64String(challenge.Challenge); }
            catch (FormatException) { return null; }
            var answer = RelayIdentityProof.Answer(RelayIdentityProof.LoginTo.Services, me.PrivateKey, bytes, challenge.Id);
            if (answer is null) return null;
            var body = new TokenRequest(Convert.ToBase64String(me.PublicKey), challenge.Id, Convert.ToBase64String(answer));
            var r = await RawAsync<TokenResponse>(HttpMethod.Post, ServicesRoutes.AuthToken, body, null, ct).ConfigureAwait(false);
            if (r.Value is not { } token) return null;
            _token = token.Token;
            _tokenKey = me.PublicKey;
            _tokenUntil = _clock() + ServicesLimits.TokenLifetime - TokenMargin;
            return _token;
        }
        finally { _tokenGate.Release(); }
    }

    private async Task<ChallengeResponse?> GetChallengeAsync(CancellationToken ct = default)
    {
        if (!IsAvailable) return null;
        return (await RawAsync<ChallengeResponse>(HttpMethod.Get, ServicesRoutes.AuthChallenge, null, null, ct).ConfigureAwait(false)).Value;
    }

    // ---- Calls ----

    public async Task<ServicesResult<T>> SendAsync<T>(HttpMethod method, string route, object? body = null, CancellationToken ct = default) where T : class
    {
        if (!IsAvailable) return new ServicesResult<T>(null, 0);
        for (var attempt = 0; ; attempt++)
        {
            string? token;
            try { token = await GetTokenAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return new ServicesResult<T>(null, 0); } // waiting for another call's token
            if (token is null) return new ServicesResult<T>(null, TokenFailureStatus());
            var r = await RawAsync<T>(method, route, body, token, ct).ConfigureAwait(false);
            if (r.Status == (int)HttpStatusCode.Unauthorized && attempt == 0)
            {
                lock (_lock) { if (_token == token) _token = null; } // prove again, once (another call may have done so already)
                continue;
            }
            return r;
        }
    }

    public async Task<ServicesResult> SendAsync(HttpMethod method, string route, object? body = null, CancellationToken ct = default)
    {
        var r = await SendAsync<EmptyBody>(method, route, body, ct).ConfigureAwait(false);
        return new ServicesResult(r.Status, r.Code, r.Side);
    }

    // The status to report when no token could be had: unreachable unless Services answered something.
    private int _lastStatus;
    private int TokenFailureStatus() => _lastStatus is 0 or 200 ? 0 : _lastStatus;

    /// <summary>Services' answer to a call with no body that matters.</summary>
    private sealed record EmptyBody;

    private async Task<ServicesResult<T>> RawAsync<T>(HttpMethod method, string route, object? body, string? token, CancellationToken ct) where T : class
    {
        try
        {
            using var request = new HttpRequestMessage(method, _url + route);
            if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body is not null)
                request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, body.GetType(), ServicesJson.Options))
                { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(SilenceTimeout);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            _lastStatus = status;
            SetReachable(true);
            var bytes = await ReadBodyAsync(response.Content, timeout).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                if (typeof(T) == typeof(EmptyBody) || bytes.Length == 0) return new ServicesResult<T>(null, status);
                var value = ServicesJson.Deserialize<T>(bytes);
                return value is null ? new ServicesResult<T>(null, 502) : new ServicesResult<T>(value, status);
            }
            return new ServicesResult<T>(null, status, ReadString(bytes, ServicesErrors.CodeExtension), ReadString(bytes, ServicesErrors.SideExtension));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException)
        {
            if (ct.IsCancellationRequested) return new ServicesResult<T>(null, 0);
            _logger.LogDebug(ex, "Relay Services unreachable ({Route})", route);
            _lastStatus = 0;
            SetReachable(false);
            return new ServicesResult<T>(null, 0);
        }
    }

    private async Task<byte[]> ReadBodyAsync(HttpContent content, CancellationTokenSource timeout)
    {
        using var body = new MemoryStream();
        var stream = await content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            var buffer = new byte[16 * 1024];
            while (await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false) is > 0 and var read)
            {
                body.Write(buffer, 0, read);
                timeout.CancelAfter(SilenceTimeout);
            }
        }
        return body.ToArray();
    }

    // An extension member of a ProblemDetails.
    private static string? ReadString(byte[] bytes, string member)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(member, out var value)
                   && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    private void SetReachable(bool reachable)
    {
        bool changed, lost, back = false;
        lock (_lock)
        {
            var before = StateLocked();
            lost = _reachable && !reachable;
            _reachable = reachable;
            _failed = !reachable;
            if (!reachable) _wasUnreachable = true;
            else if (_wasUnreachable) { back = true; _wasUnreachable = false; }
            changed = StateLocked() != before;
        }
        if (changed) OnChanged?.Invoke();
        if (back) Reconnected?.Invoke();
        if (lost) ConnectAgain();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _identity.OnIdentityChanged -= OnIdentityChanged;
        _cts.Cancel();
        IServicesHubLink? hub;
        lock (_lock) { hub = _hub; _hub = null; }
        if (hub is not null) _ = hub.DisposeAsync().AsTask();
    }
}
