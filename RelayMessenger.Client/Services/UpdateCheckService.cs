namespace RelayMessenger.Client.Services;

/// <summary>
/// Tells the open app when a newer release has been published. Every release writes its id into <c>index.html</c>
/// (<c>&lt;meta name="relay-release"&gt;</c>); that is compared with the release compiled into the running build
/// (<see cref="AppVersion.Current"/>, never a value fetched at start-up: a resumed old build would otherwise adopt the new version
/// as its own) at start-up (<see cref="StartAsync"/>) and each time the app comes back to the foreground or reconnects to the relay
/// (<see cref="CheckAgainAsync"/>, from <c>Pages/Index.razor</c>): an installed app resumed on a phone, a tab switched back to, or
/// the relay restarted under a page that stays on screen. There is no timer: such a page finds out at its next reconnect. Before
/// the app starts, <c>index.html</c> itself knows the served release (a page that just came over the network is it; a page the
/// browser restored from its cache asks, and reloads when it is old), so the start-up check usually needs no request.
/// Dev builds ("dev") report nothing.
/// </summary>
public sealed class UpdateCheckService
{
    /// <summary>The page itself (index.html), asked for as the site root: hosts such as Cloudflare Pages redirect
    /// <c>/index.html</c> to <c>/</c>, which would cost every check a second round trip.</summary>
    internal const string IndexFile = "./";

    /// <summary>Checks closer together than this are skipped (switching tabs back and forth, a connection that comes and goes).</summary>
    internal static readonly TimeSpan MinGap = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly ILogger<UpdateCheckService> _logger;
    private readonly TimeProvider _clock;
    private readonly string _runningVersion;
    private DateTimeOffset? _lastCheck;

    public UpdateCheckService(HttpClient http, ILogger<UpdateCheckService> logger) : this(http, logger, TimeProvider.System) { }

    internal UpdateCheckService(HttpClient http, ILogger<UpdateCheckService> logger, TimeProvider clock, string? runningVersion = null)
    {
        _runningVersion = runningVersion ?? AppVersion.Current;
        _http = http;
        _logger = logger;
        _clock = clock;
    }

    public bool UpdateAvailable { get; private set; }

    public event Action? OnChanged;

    /// <summary>The app has started. <paramref name="servedAtStart"/> is the served release <c>index.html</c> learned before the
    /// app started (<c>js/ui.js</c> <c>servedAtStart</c>): it counts as a check, with no request. Without one (it did not ask, or got
    /// no answer in time) this asks.</summary>
    public Task StartAsync(string? servedAtStart)
    {
        if (string.IsNullOrEmpty(servedAtStart)) return CheckAgainAsync();
        _lastCheck = _clock.GetUtcNow();
        Compare(servedAtStart);
        return Task.CompletedTask;
    }

    /// <summary>The app came back to the foreground or reconnected to the relay: look for a newer release (at most once per <see cref="MinGap"/>).</summary>
    public Task CheckAgainAsync()
    {
        if (UpdateAvailable) return Task.CompletedTask;
        if (_lastCheck is { } last && _clock.GetUtcNow() - last < MinGap) return Task.CompletedTask;
        return CheckAsync();
    }

    internal async Task CheckAsync()
    {
        _lastCheck = _clock.GetUtcNow();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{IndexFile}?t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}");
            request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true, NoStore = true };
            using var response = await _http.SendAsync(request);
            if (!response.IsSuccessStatusCode) return;
            if (ParseVersion(await response.Content.ReadAsStringAsync()) is { } version) Compare(version);
        }
        catch (Exception ex) // a timeout too, which HttpClient reports as a cancellation
        {
            _lastCheck = null; // no network yet: the reconnect that follows must not be skipped as too soon
            _logger.LogDebug(ex, "Update check failed");
        }
    }

    private void Compare(string served)
    {
        if (served == _runningVersion || _runningVersion == "dev" || UpdateAvailable) return;
        UpdateAvailable = true;
        OnChanged?.Invoke();
    }

    private static readonly System.Text.RegularExpressions.Regex Stamp = new(@"<meta name=""relay-release"" content=""([0-9A-Za-z._-]+)""", System.Text.RegularExpressions.RegexOptions.Compiled);

    // The release index.html names; a page without one (a host's error page) or with the placeholder (a dev index) is ignored.
    internal static string? ParseVersion(string body) => Stamp.Match(body) is { Success: true } m ? m.Groups[1].Value : null;
}
