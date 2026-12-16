using Microsoft.Extensions.Options;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Options;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services;

/// <summary>What the push service last said about a channel's notifications key.</summary>
public enum KeyCheck
{
    /// <summary>Not asked (no key, not supported, or not yet).</summary>
    None,
    Checking,
    Accepted,
    Rejected,
    Unreachable,
}

/// <summary>
/// Push notifications per channel (docs/push-notifications-poc-plan.md): key checks, registration with the push service,
/// asking for the permission, and opening a tapped notification. Client only: nothing is published and nothing reaches the
/// relay or a radio. No call into the service waits for HTTP, except <see cref="CheckAsync"/>; views follow
/// <see cref="OnChanged"/>.
/// </summary>
public sealed class NotificationService : IDisposable
{
    // What a check is about: another PSK or another key asks again.
    private readonly record struct CheckId(string Name, string Psk, string Key);

    private readonly PushClient _client;
    private readonly INotificationInterop _interop;
    private readonly ChannelService _channels;
    private readonly MeshIdentityService _identity;
    private readonly AppNavigationState _nav;
    private readonly ILogger<NotificationService> _logger;

    private readonly object _gate = new();
    private readonly Dictionary<CheckId, KeyCheck> _checks = [];
    private readonly Dictionary<CheckId, Task> _checking = [];
    private readonly List<Task> _background = [];
    private HashSet<CheckId> _registered = [];
    // What the service was last told in this visit ("" = nothing to push); null = tell it again.
    private string? _sent;
    private bool _registering, _registerAgain;
    private Task? _start;

    public NotificationService(IOptions<PushServiceOptions> options, PushClient client, INotificationInterop interop,
        ChannelService channels, MeshIdentityService identity, AppNavigationState nav, ILogger<NotificationService> logger)
    {
        IsAvailable = !string.IsNullOrWhiteSpace(options.Value.Url);
        _client = client;
        _interop = interop;
        _channels = channels;
        _identity = identity;
        _nav = nav;
        _logger = logger;
    }

    /// <summary>The build has a push service URL. False: nothing of this feature shows, runs or is requested.</summary>
    public bool IsAvailable { get; }

    /// <summary>Android (the POC) with a browser that can do push.</summary>
    public bool IsSupported { get; private set; }

    /// <summary><c>default</c>, <c>granted</c> or <c>denied</c>.</summary>
    public string Permission { get; private set; } = "default";

    public event Action? OnChanged;

    /// <summary>Called by the shell after its first render: support and permission, taps, key checks, re-registration. Never prompts.</summary>
    public Task StartAsync() => IsAvailable ? _start ??= StartCoreAsync() : Task.CompletedTask;

    private async Task StartCoreAsync()
    {
        Apply(await _interop.ReadAsync().ConfigureAwait(false));
        await _interop.ListenAsync(OpenAsync).ConfigureAwait(false);
        _channels.OnChannelsChanged += Sync;
        _identity.OnIdentityChanged += Sync;
        Raise();
        Sync(); // endpoints can rotate, so every load registers again
    }

    /// <summary>The app came back to the front: permission and state are read again.</summary>
    public async Task RefreshAsync()
    {
        if (!IsAvailable || _start is not { } start) return;
        await start.ConfigureAwait(false);
        if (Apply(await _interop.ReadAsync().ConfigureAwait(false))) Raise();
        Sync(); // retries what was unreachable; a registration that stands is not sent again
    }

    /// <summary>A tapped notification (or <c>#open=</c>): opens the conversation <paramref name="id"/> (<c>c:Name</c>); unknown ones are ignored.</summary>
    public async Task OpenAsync(string id)
    {
        if (!IsAvailable || id is null) return;
        await _channels.EnsureLoadedAsync().ConfigureAwait(false);
        if (MessageTombstones.KeyOf(id)?.Channel is not { } name || _channels.Find(name) is null) return;
        _nav.OpenConversation(ConversationKey.ForChannel(name));
    }

    /// <summary>The cached check of this name, PSK and key (also of a channel not saved yet). Never calls the service.</summary>
    public KeyCheck CheckOf(ChannelConfig channel)
    {
        lock (_gate) return _checks.GetValueOrDefault(IdOf(channel));
    }

    /// <summary>Asks the service about this channel's key; the result is read with <see cref="CheckOf"/>.</summary>
    public async Task CheckAsync(ChannelConfig channel)
    {
        if (!IsAvailable) return;
        if (_start is { } start) await start.ConfigureAwait(false);
        if (IsSupported) await CheckManyAsync([channel]).ConfigureAwait(false);
    }

    /// <summary>The service has this browser registered for this channel as it is.</summary>
    public bool IsRegistered(ChannelConfig channel)
    {
        lock (_gate) return _registered.Contains(IdOf(channel));
    }

    /// <summary>Whether an invite page's switch starts on: supported, not blocked and the link has a key.</summary>
    public bool StartsOn(string? pushKey) => IsAvailable && IsSupported && Permission != "denied" && !string.IsNullOrEmpty(pushKey);

    /// <summary>
    /// Whether an invite for a channel already joined would change its notifications (another key, or the switch off): the
    /// channel page then opens for review instead of the thread.
    /// </summary>
    public bool Offers(ChannelConfig offered, ChannelConfig saved)
        => StartsOn(offered.PushKey) && (saved.PushKey != offered.PushKey || !saved.Notify);

    /// <summary>Asks for the system permission. Call straight from a tap, before any await.</summary>
    public async Task RequestPermissionAsync()
    {
        if (!IsAvailable || !IsSupported) return;
        var answer = await _interop.RequestPermissionAsync().ConfigureAwait(false);
        if (SetPermission(answer)) Raise();
        Sync();
    }

    /// <summary>
    /// Save or Join of <paramref name="saving"/>: asks for the permission when it is switched on and still needs it. Call
    /// straight from the tap, before any await.
    /// </summary>
    public void RequestPermissionFor(ChannelConfig saving)
    {
        if (!saving.Notify || string.IsNullOrEmpty(saving.PushKey) || Permission != "default" || CheckOf(saving) == KeyCheck.Rejected) return;
        Background(RequestPermissionAsync);
    }

    /// <summary>For tests: completes once no check or registration is running.</summary>
    internal async Task IdleAsync()
    {
        while (true)
        {
            Task[] running;
            lock (_gate) running = _background.Where(t => !t.IsCompleted).ToArray();
            if (running.Length == 0) return;
            await Task.WhenAll(running).ConfigureAwait(false);
        }
    }

    // Returns true when support or permission changed.
    private bool Apply(NotificationEnv env)
    {
        var supported = env.Supported && env.Device == "android";
        var changed = supported != IsSupported;
        IsSupported = supported;
        return SetPermission(env.Permission) || changed;
    }

    private bool SetPermission(string? answer)
    {
        var permission = answer is "granted" or "denied" ? answer : "default";
        if (permission == Permission) return false;
        Permission = permission;
        // A revoked permission takes the browser's subscription with it: register from scratch.
        lock (_gate)
        {
            _sent = null;
            _registered = [];
        }
        return true;
    }

    // Checks the saved keys and brings the registration up to date, in the background.
    private void Sync()
    {
        if (!IsSupported) return; // not even a check
        Background(async () =>
        {
            await _channels.EnsureLoadedAsync().ConfigureAwait(false);
            await CheckManyAsync(_channels.Configs).ConfigureAwait(false);
        });
        Background(RegisterAsync);
    }

    // One /check for those not yet answered (an unreachable one is asked again); waits for checks already under way.
    private Task CheckManyAsync(IReadOnlyList<ChannelConfig> channels)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ask = new List<ChannelConfig>();
        var waits = new List<Task>();
        var changed = false;
        lock (_gate)
        {
            foreach (var channel in channels)
            {
                if (string.IsNullOrEmpty(channel.PushKey)) continue;
                var id = IdOf(channel);
                if (_checking.TryGetValue(id, out var running))
                {
                    waits.Add(running);
                    continue;
                }
                if (_checks.GetValueOrDefault(id) is KeyCheck.Accepted or KeyCheck.Rejected) continue;
                changed = true;
                if (!PushProof.IsValidKey(channel.PushKey) || !PushClient.CanProve(channel))
                {
                    _checks[id] = KeyCheck.Rejected; // nothing the service could accept
                    continue;
                }
                _checks[id] = KeyCheck.Checking;
                _checking[id] = done.Task;
                ask.Add(channel);
            }
        }
        if (changed) Raise();
        if (ask.Count > 0)
        {
            waits.Add(done.Task);
            Background(() => AskServiceAsync(ask, done));
        }
        return Task.WhenAll(waits);
    }

    private async Task AskServiceAsync(List<ChannelConfig> channels, TaskCompletionSource done)
    {
        IReadOnlyDictionary<string, string>? results = null;
        try
        {
            var identity = await _identity.GetAsync().ConfigureAwait(false);
            results = await _client.CheckAsync(identity, channels).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Checking the notification keys failed");
        }

        var retry = false;
        lock (_gate)
        {
            foreach (var channel in channels)
            {
                var id = IdOf(channel);
                _checking.Remove(id);
                _checks[id] = results is null ? KeyCheck.Unreachable
                    : results.GetValueOrDefault(channel.Name) == PushResults.Allowed ? KeyCheck.Accepted
                    : KeyCheck.Rejected;
                retry |= _checks[id] == KeyCheck.Accepted && _sent is null;
            }
        }
        Raise();
        done.SetResult();
        // The service answers again after a registration that failed.
        if (retry) Background(RegisterAsync);
    }

    // One registration at a time, each with the state as it then is, so an older one never overwrites a newer one.
    private async Task RegisterAsync()
    {
        lock (_gate)
        {
            _registerAgain = true;
            if (_registering) return;
            _registering = true;
        }
        while (true)
        {
            lock (_gate)
            {
                if (!_registerAgain)
                {
                    _registering = false;
                    return;
                }
                _registerAgain = false;
            }
            try
            {
                await RegisterOnceAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Registering for notifications failed");
            }
        }
    }

    private async Task RegisterOnceAsync()
    {
        // Before the load the list holds the default channel only, which would read as "everything switched off".
        await _channels.EnsureLoadedAsync().ConfigureAwait(false);
        var wanted = _channels.Configs
            .Where(c => c.Notify && PushProof.IsValidKey(c.PushKey) && PushClient.CanProve(c))
            .OrderBy(c => c.Name, StringComparer.Ordinal)
            .ToList();
        if (wanted.Count == 0)
        {
            await RemoveAsync().ConfigureAwait(false);
            return;
        }
        if (Permission != "granted") return;

        try
        {
            var identity = await _identity.GetAsync().ConfigureAwait(false);
            var sent = string.Join('\n', wanted.Select(c => $"{c.Name}\n{c.Psk}\n{c.PushKey}").Prepend(Convert.ToBase64String(identity.PublicKey)));
            if (sent == _sent) return;

            var vapid = await _client.GetVapidKeyAsync().ConfigureAwait(false);
            var subscription = await _interop.SubscribeAsync(vapid).ConfigureAwait(false)
                               ?? throw new InvalidOperationException("The browser made no push subscription.");
            var response = await _client.SubscribeAsync(identity, subscription, wanted).ConfigureAwait(false);

            var accepted = (response.Accepted ?? []).ToHashSet(StringComparer.Ordinal);
            var rejected = (response.Rejected ?? []).ToHashSet(StringComparer.Ordinal);
            lock (_gate)
            {
                _registered = wanted.Where(c => accepted.Contains(c.Name)).Select(IdOf).ToHashSet();
                foreach (var channel in wanted)
                {
                    if (accepted.Contains(channel.Name)) _checks[IdOf(channel)] = KeyCheck.Accepted;
                    else if (rejected.Contains(channel.Name)) _checks[IdOf(channel)] = KeyCheck.Rejected;
                }
                _sent = sent;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Registering for notifications failed");
            lock (_gate)
            {
                _sent = null;
                _registered = [];
                foreach (var channel in wanted) _checks[IdOf(channel)] = KeyCheck.Unreachable;
            }
        }
        Raise();
    }

    // Nothing is switched on: the service forgets the endpoint, then the browser drops it. Without a subscription (nothing
    // was ever switched on) neither happens.
    private async Task RemoveAsync()
    {
        if (_sent == "") return;
        if (await _interop.GetSubscriptionAsync().ConfigureAwait(false) is { } subscription)
        {
            try
            {
                var identity = await _identity.GetAsync().ConfigureAwait(false);
                await _client.SubscribeAsync(identity, subscription, []).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Dropped all the same: the service deletes an endpoint the push service no longer knows.
                _logger.LogDebug(ex, "Removing the notification registration failed");
            }
            await _interop.UnsubscribeAsync().ConfigureAwait(false);
        }
        lock (_gate)
        {
            _sent = "";
            _registered = [];
        }
        Raise();
    }

    private static CheckId IdOf(ChannelConfig channel)
        => new(channel.Name.Trim(), channel.Psk?.Trim() ?? "", channel.PushKey ?? "");

    private void Background(Func<Task> work)
    {
        var task = GuardAsync(work);
        lock (_gate)
        {
            _background.RemoveAll(t => t.IsCompleted);
            if (!task.IsCompleted) _background.Add(task);
        }
    }

    private async Task GuardAsync(Func<Task> work)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Notification work failed");
        }
    }

    private void Raise() => OnChanged?.Invoke();

    public void Dispose()
    {
        _channels.OnChannelsChanged -= Sync;
        _identity.OnIdentityChanged -= Sync;
    }
}
