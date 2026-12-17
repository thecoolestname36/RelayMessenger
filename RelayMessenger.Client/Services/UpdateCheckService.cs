namespace RelayMessenger.Client.Services;

/// <summary>
/// Tells the open app when a newer release has been published. Every release stamps its asset links in <c>index.html</c> with <c>?v={release}</c>; that stamp is compared
/// with the release compiled into the running build (<see cref="AppVersion.Current"/>, never a value fetched at start-up:
/// a resumed old build would otherwise adopt the new version as its own) and read each time the app comes back to the foreground
/// or reconnects to the relay (<see cref="CheckAgainAsync"/>, from <c>Pages/Index.razor</c>): an installed app resumed on a phone,
/// a tab switched back to, or the relay restarted under a page that stays on screen. There is no timer: such a page finds out
/// at its next reconnect, and a fresh load is always the newest release anyway (<c>index.html</c> is not cached).
/// Dev builds ("dev") report nothing.
/// </summary>
public sealed class UpdateCheckService
{
    internal const string IndexFile = "index.html";

    /// <summary>Checks closer together than this are skipped (switching tabs back and forth, a connection that comes and goes).</summary>
    internal static readonly TimeSpan MinGap = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly ILogger<UpdateCheckService> _logger;
    private readonly TimeProvider _clock;
    private bool _started;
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

    /// <summary>Checks once at start-up: a build that was served stale can already be behind.</summary>
    public void Start()
    {
        if (_started) return;
        _started = true;
        _ = CheckAsync();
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
            var version = ParseVersion(await response.Content.ReadAsStringAsync());
            if (version == null) return;
            if (version != _runningVersion && _runningVersion != "dev" && !UpdateAvailable)
            {
                UpdateAvailable = true;
                OnChanged?.Invoke();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _lastCheck = null; // no network yet: the reconnect that follows must not be skipped as too soon
            _logger.LogDebug(ex, "Update check failed");
        }
    }

    private static readonly System.Text.RegularExpressions.Regex Stamp = new(@"\?v=([0-9A-Za-z._-]+)""", System.Text.RegularExpressions.RegexOptions.Compiled);

    // The release stamp of our own asset links; a page without one (a host's error page, a dev index) is ignored.
    internal static string? ParseVersion(string body) => Stamp.Match(body) is { Success: true } m ? m.Groups[1].Value : null;
}
