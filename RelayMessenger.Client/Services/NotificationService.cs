using System.Text.Json;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services.History;
using RelayMessenger.Client.Services.Notifications;
using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>
/// Push notifications per chat and for this device (docs/relay-services-plan.md §3): <see cref="IChatNotifications"/> over
/// <see cref="PushClient"/>. A chat notifies only while History keeps it (a DM: the history lease is the whole approval, for
/// both members; a channel also needs a push lease holding its key). Client only: nothing is published and nothing reaches
/// the relay or a radio. Nothing waits for HTTP except the explicit calls; views follow <see cref="OnChanged"/>.
/// </summary>
public sealed class NotificationService : IChatNotifications, IDisposable
{
    /// <summary>localStorage: <c>1</c> when "Notifications on this device" was switched off.</summary>
    public const string DeviceOffKey = "notify_device_off";

    /// <summary>localStorage: JSON array of peer node numbers whose DMs are muted (my own switch off).</summary>
    public const string MutedKey = "notify_muted_dms";

    /// <summary>localStorage: JSON array of chats where the user tapped "Ask the admin" for notifications.</summary>
    public const string AskedAdminKey = "notify_asked_admin";

    private readonly IRelayServicesClient _services;
    private readonly PushClient _client;
    private readonly INotificationInterop _interop;
    private readonly ChannelService _channels;
    private readonly MeshIdentityService _identity;
    private readonly AppNavigationState _nav;
    private readonly HistorySync _sync;
    private readonly RelayHistoryService _history;
    private readonly IStorageInterop _storage;
    private readonly ILogger<NotificationService> _logger;

    private readonly object _gate = new();
    private readonly List<Task> _background = [];
    private Dictionary<string, PushChannelState> _channelStates = new(StringComparer.Ordinal);
    private HashSet<uint> _muted = [];
    private bool _deviceOff;
    private bool _stateLoaded;
    private string? _sent; // what the last registration said ("" = removed); null = tell Services again
    private HashSet<string> _registeredOn = new(StringComparer.Ordinal); // the conversations the last registration was stored for
    private bool _registering, _registerAgain;
    private bool _checking, _checkAgain;
    private bool _wasTrusted;
    private Task? _start;
    private volatile bool _running; // StartCoreAsync got far enough: checks and registration may run

    public NotificationService(IRelayServicesClient services, PushClient client, INotificationInterop interop, ChannelService channels,
        MeshIdentityService identity, AppNavigationState nav, HistorySync sync, RelayHistoryService history, IStorageInterop storage,
        ILogger<NotificationService> logger)
    {
        _services = services;
        _client = client;
        _interop = interop;
        _channels = channels;
        _identity = identity;
        _nav = nav;
        _sync = sync;
        _history = history;
        _storage = storage;
        _logger = logger;
    }

    /// <summary><c>RelayServices:Url</c> is set and the browser can do Web Push.</summary>
    public bool IsAvailable => _services.IsAvailable && IsSupported;

    /// <summary>The browser can do push (an iPhone is not supported yet).</summary>
    public bool IsSupported { get; private set; }

    /// <summary><c>default</c>, <c>granted</c> or <c>denied</c>.</summary>
    public string Permission { get; private set; } = "default";

    public bool DeviceEnabled => !_deviceOff;

    public event Action? OnChanged;

    // ---- Start ----

    /// <summary>Called by the shell after its first render: support and permission, taps, Services, registration. Never prompts.</summary>
    public Task StartAsync() => _services.IsAvailable ? _start ??= StartCoreAsync() : Task.CompletedTask;

    private async Task StartCoreAsync()
    {
        await LoadStateAsync().ConfigureAwait(false);
        Apply(await _interop.ReadAsync().ConfigureAwait(false));
        await _interop.ListenAsync(OpenAsync).ConfigureAwait(false);
        _channels.OnChannelsChanged += Sync;
        _identity.OnIdentityChanged += OnIdentity;
        _sync.StatusesChanged += Sync;
        _services.OnChanged += OnServices;
        _services.AccessChanged += OnAccessChanged;
        _services.Reconnected += OnReconnected;
        _history.AskedLeasesAdded += OnAskedLeases;
        _wasTrusted = Trusted;
        _running = true;
        _ = _services.StartAsync();
        Raise();
        Sync(); // endpoints can rotate, so every load registers again
    }

    /// <summary>The app came back to the front: permission and state are read again, and the open thread's notifications are closed.</summary>
    public async Task RefreshAsync()
    {
        if (_nav.CurrentView == AppView.Conversations && _nav.OpenThread is { } open) await CloseShownAsync(open).ConfigureAwait(false);
        if (!_services.IsAvailable || _start is not { } start) return;
        await start.ConfigureAwait(false);
        if (Apply(await _interop.ReadAsync().ConfigureAwait(false))) Raise();
        Sync();
    }

    public Task CloseShownAsync(ConversationKey thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        return _interop.CloseShownAsync(MessageTombstones.ConversationId(thread));
    }

    /// <summary>A tapped notification (or <c>#open=</c>): opens the conversation <paramref name="id"/> (<c>c:Name</c> or <c>d:node</c>); unknown ones are ignored.</summary>
    public async Task OpenAsync(string id)
    {
        if (!_services.IsAvailable || id is null) return;
        var key = MessageTombstones.KeyOf(id);
        if (key is null) return;
        if (key.Channel is { } name)
        {
            await _channels.EnsureLoadedAsync().ConfigureAwait(false);
            if (_channels.Find(name) is null) return;
        }
        _nav.OpenConversation(key);
    }

    // ---- State of one chat ----

    private bool Trusted => _services.Access is ServicesAccess.Admin or ServicesAccess.Approved;

    public ChatNotificationState GetState(string conversation)
    {
        var hidden = new ChatNotificationState(ChatNotificationAvailability.Hidden, false, false, null, false, false);
        if (!IsAvailable || !KeyedConversationId.TryParse(conversation, out var id)) return hidden;
        _sync.Statuses.TryGetValue(conversation, out var status);
        var kept = status is { Stored: true } or { Kept: true };
        var request = status?.Request;
        PushChannelState? channelState = null;
        ChannelConfig? config = null;
        var mine = false;
        if (id.IsDirect)
        {
            var peer = Peer(id);
            lock (_gate) { mine = !_muted.Contains(peer); }
        }
        else
        {
            config = _channels.Configs.FirstOrDefault(c => c.Name == id.ChannelName && PushClient.ConversationOf(c) == conversation);
            if (config is null) return hidden;
            mine = config.Notify;
            lock (_gate) { _channelStates.TryGetValue(config.Name, out channelState); }
            if (channelState is not null && channelState.Conversation != conversation) channelState = null;
        }
        var trustedOnly = channelState?.TrustedOnly ?? false;
        var keyNotice = !id.IsDirect && !trustedOnly && !id.IsKeyless;
        var availability =
            !_services.IsReachable ? ChatNotificationAvailability.Offline
            : id.IsKeyless ? ChatNotificationAvailability.Unencrypted
            : Permission == "denied" ? ChatNotificationAvailability.Blocked
            : Enabled(id, kept, channelState) ? ChatNotificationAvailability.Enabled
            : Trusted ? ChatNotificationAvailability.CanEnable
            : ChatNotificationAvailability.NeedsTrust;
        return new ChatNotificationState(availability, mine, trustedOnly, request, kept, keyNotice, Trusted);
    }

    public async Task<bool> UpdateStateAsync(string conversation)
    {
        if (!_services.IsAvailable) return false;
        var kept = await _sync.RefreshStatusesAsync(conversation).ConfigureAwait(false);
        return await CheckOnceAsync().ConfigureAwait(false) && kept;
    }

    // A DM: History keeps it. A channel: History keeps it and a push lease holds its key.
    private static bool Enabled(KeyedConversationId id, bool kept, PushChannelState? state)
        => kept && (id.IsDirect || state is { Enabled: true });

    private uint Peer(KeyedConversationId id)
    {
        var me = _identity.Current?.NodeNum ?? 0;
        return id.NodeA == me ? id.NodeB : id.NodeA;
    }

    // ---- Commands ----

    public async Task SetDeviceEnabledAsync(bool enabled)
    {
        await LoadStateAsync().ConfigureAwait(false);
        if (_deviceOff == !enabled) return;
        _deviceOff = !enabled;
        await SaveAsync(DeviceOffKey, enabled ? "0" : "1").ConfigureAwait(false);
        lock (_gate) { _sent = null; }
        Raise();
        Sync();
    }

    public async Task<ServicesResult> EnableAsync(string conversation)
    {
        if (!_services.IsAvailable || !KeyedConversationId.TryParse(conversation, out var id)) return new ServicesResult(0);
        if (id.IsKeyless) return new ServicesResult(409, ServicesErrors.Keyless);
        _sync.Statuses.TryGetValue(conversation, out var status);
        var kept = status is { Stored: true } or { Kept: true };
        if (id.IsDirect)
        {
            if (!kept && Failure(await _history.AddLeaseAsync(conversation).ConfigureAwait(false)) is { } failed) return failed;
            Sync();
            return new ServicesResult(200);
        }
        var config = _channels.Configs.FirstOrDefault(c => c.Name == id.ChannelName && PushClient.ConversationOf(c) == conversation);
        if (config is null) return new ServicesResult(400, ServicesErrors.BadRequest);
        // History first (only when nobody keeps it), then the push lease with the sealed key.
        if (!kept && Failure(await _history.AddLeaseAsync(conversation).ConfigureAwait(false)) is { } historyFailed) return historyFailed;
        var me = await _identity.GetAsync().ConfigureAwait(false);
        var lease = await _client.AddChannelLeaseAsync(me, config).ConfigureAwait(false);
        if (!lease.Ok) return new ServicesResult(lease.Status, lease.Code);
        await _channels.SetNotifyAsync(config.Name, true).ConfigureAwait(false);
        Sync();
        return new ServicesResult(lease.Status);
    }

    public async Task<ServicesResult> DisableForEveryoneAsync(string conversation)
    {
        if (!_services.IsAvailable || !KeyedConversationId.TryParse(conversation, out var id)) return new ServicesResult(0);
        if (id.IsDirect) return new ServicesResult(400, ServicesErrors.BadRequest); // a DM is turned off by its history switch
        var r = await _client.RemoveChannelLeaseForEveryoneAsync(conversation).ConfigureAwait(false);
        Sync();
        return new ServicesResult(r.Status, r.Code);
    }

    public async Task SetMineAsync(string conversation, bool on)
    {
        if (!KeyedConversationId.TryParse(conversation, out var id)) return;
        if (id.IsDirect)
        {
            await LoadStateAsync().ConfigureAwait(false);
            var peer = Peer(id);
            lock (_gate) { if (!(on ? _muted.Remove(peer) : _muted.Add(peer))) return; }
            await SaveAsync(MutedKey, JsonSerializer.Serialize(_muted.Order())).ConfigureAwait(false);
            lock (_gate) { _sent = null; }
            Raise();
            Sync();
            return;
        }
        if (_channels.Configs.FirstOrDefault(c => c.Name == id.ChannelName) is { } config) await _channels.SetNotifyAsync(config.Name, on).ConfigureAwait(false);
        Raise();
    }

    public async Task<ServicesResult> AskAdminAsync(string conversation)
    {
        if (!_services.IsAvailable || !KeyedConversationId.TryParse(conversation, out var id)) return new ServicesResult(0);
        // The tap also asks for the browser permission, so an approval registers with no further tap.
        var permission = RequestPermissionAsync();
        var label = _identity.Current?.LongName;
        var r = await _services.SendAsync(HttpMethod.Post, ServicesRoutes.AccessRequests,
            new AccessRequestBody(id.IsDirect ? ServicesModules.History : ServicesModules.Push, conversation,
                string.IsNullOrWhiteSpace(label) ? null : label.Length <= ServicesLimits.MaxLabelLength ? label : label[..ServicesLimits.MaxLabelLength])).ConfigureAwait(false);
        await permission.ConfigureAwait(false);
        if (r.Ok)
        {
            await RememberAskedAdminAsync(conversation).ConfigureAwait(false);
            await _sync.RefreshStatusesAsync(conversation).ConfigureAwait(false); // the request (pending) is part of the status
        }
        Raise();
        return r;
    }

    public async Task RequestPermissionAsync()
    {
        if (!_services.IsAvailable || !IsSupported) return;
        var answer = await _interop.RequestPermissionAsync().ConfigureAwait(false);
        if (SetPermission(answer)) Raise();
        Sync();
    }

    // ---- After an approval ----

    private void OnServices()
    {
        var trusted = Trusted;
        var first = trusted && !_wasTrusted;
        _wasTrusted = trusted;
        if (first) Background(AddAskedAsync);
        Raise();
    }

    private void OnAccessChanged()
    {
        if (Trusted) Background(AddAskedAsync);
        Sync();
    }

    private void OnReconnected()
    {
        lock (_gate) { _sent = null; }
        if (Trusted) Background(AddAskedAsync); // what an approval could not add because the connection went
        Sync();
    }

    private void OnAskedLeases(IReadOnlyList<string> _) => Sync();

    // The leases of every chat where the user asked for notifications: history (when nobody keeps it) and, on a channel, the key.
    private async Task AddAskedAsync()
    {
        var asked = await ReadListAsync(AskedAdminKey).ConfigureAwait(false);
        if (asked.Count == 0) return;
        var left = new List<string>();
        foreach (var conversation in asked)
        {
            var r = await EnableAsync(conversation).ConfigureAwait(false);
            if (r.Unreachable) left.Add(conversation); // asked again at the next change or reconnect
        }
        await SaveAsync(AskedAdminKey, JsonSerializer.Serialize(left)).ConfigureAwait(false);
    }

    private async Task RememberAskedAdminAsync(string conversation)
    {
        var list = await ReadListAsync(AskedAdminKey).ConfigureAwait(false);
        if (list.Contains(conversation)) return;
        list.Add(conversation);
        await SaveAsync(AskedAdminKey, JsonSerializer.Serialize(list.TakeLast(ServicesLimits.MaxConversations))).ConfigureAwait(false);
    }

    private static ServicesResult? Failure(RelayResult result)
        => result.Ok ? null : new ServicesResult(result.Error is "not-connected" ? 0 : 409, result.Error);

    // ---- Checks and registration ----

    // Keeps what Services say about every provable channel, and registers this browser for the ones switched on.
    private void Sync()
    {
        if (!_services.IsAvailable || !_running) return;
        Background(CheckAsync);
        Background(RegisterAsync);
    }

    private void OnIdentity() { lock (_gate) { _sent = null; _channelStates = new(StringComparer.Ordinal); } Sync(); }

    // One check at a time, each with the state as it then is.
    private async Task CheckAsync()
    {
        lock (_gate)
        {
            _checkAgain = true;
            if (_checking) return;
            _checking = true;
        }
        while (true)
        {
            lock (_gate)
            {
                if (!_checkAgain) { _checking = false; return; }
                _checkAgain = false;
            }
            try { await CheckOnceAsync().ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogDebug(ex, "Checking the notifications failed"); }
        }
    }

    // False when Services gave no answer.
    private async Task<bool> CheckOnceAsync()
    {
        await _channels.EnsureLoadedAsync().ConfigureAwait(false);
        var provable = _channels.Configs.Where(PushClient.CanProve).ToList();
        if (provable.Count == 0)
        {
            lock (_gate) { _channelStates = new(StringComparer.Ordinal); }
            Raise();
            return true;
        }
        var me = await _identity.GetAsync().ConfigureAwait(false);
        var r = await _client.CheckAsync(me, provable).ConfigureAwait(false);
        if (r.Value is not { } states) return false;
        bool registerAgain;
        lock (_gate)
        {
            _channelStates = states.Channels.GroupBy(c => c.Name).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
            // Services can only store a channel whose key someone has uploaded: one enabled after we registered is not in it yet.
            registerAgain = provable.Any(c => c.Notify && _channelStates.TryGetValue(c.Name, out var s) && s is { Enabled: true, Conversation: { } id } && !_registeredOn.Contains(id));
            if (registerAgain) _sent = null;
        }
        Raise();
        if (registerAgain) Background(RegisterAsync);
        return true;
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
                if (!_registerAgain) { _registering = false; return; }
                _registerAgain = false;
            }
            try { await RegisterOnceAsync().ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogDebug(ex, "Registering for notifications failed"); }
        }
    }

    private async Task RegisterOnceAsync()
    {
        await LoadStateAsync().ConfigureAwait(false);
        await _channels.EnsureLoadedAsync().ConfigureAwait(false);
        if (_deviceOff) { await RemoveAsync().ConfigureAwait(false); return; }
        if (Permission != "granted" || !IsSupported) return;

        var wanted = _channels.Configs.Where(c => c.Notify && PushClient.CanProve(c)).OrderBy(c => c.Name, StringComparer.Ordinal).ToList();
        uint[] muted;
        lock (_gate) { muted = _muted.Order().ToArray(); }
        var me = await _identity.GetAsync().ConfigureAwait(false);
        var sent = string.Join('\n', wanted.Select(c => $"{c.Name}\n{c.Psk}").Prepend(string.Join(',', muted)).Prepend(Convert.ToBase64String(me.PublicKey)));
        lock (_gate) { if (sent == _sent) return; }

        var vapid = await _client.GetVapidKeyAsync().ConfigureAwait(false);
        if (vapid.Value is not { } key) { lock (_gate) { _sent = null; } return; }
        var subscription = await _interop.SubscribeAsync(key.PublicKey).ConfigureAwait(false);
        if (subscription is null) return;
        var r = await _client.SubscribeAsync(me, subscription, wanted, allDirects: true, muted).ConfigureAwait(false);
        lock (_gate) { _sent = r.Ok ? sent : null; }
        if (r.Value is { } states)
        {
            lock (_gate)
            {
                foreach (var c in states.Channels) _channelStates[c.Name] = c;
                _registeredOn = states.Channels.Where(c => c is { Enabled: true, Conversation: not null }).Select(c => c.Conversation!).ToHashSet(StringComparer.Ordinal);
            }
            Raise();
        }
    }

    // The device switch is off: Services forget the endpoint, then the browser drops it.
    private async Task RemoveAsync()
    {
        lock (_gate) { if (_sent == "") return; }
        if (await _interop.GetSubscriptionAsync().ConfigureAwait(false) is { } subscription)
        {
            await _client.UnsubscribeAsync(subscription.Endpoint).ConfigureAwait(false);
            await _interop.UnsubscribeAsync().ConfigureAwait(false);
        }
        lock (_gate) { _sent = ""; }
        Raise();
    }

    // ---- Saved state ----

    private async Task LoadStateAsync()
    {
        if (_stateLoaded) return;
        _stateLoaded = true;
        _deviceOff = await ReadAsync(DeviceOffKey).ConfigureAwait(false) == "1";
        var muted = (await ReadAsync(MutedKey).ConfigureAwait(false)) is { Length: > 0 } json ? TryRead<uint[]>(json) : null;
        lock (_gate) { _muted = new HashSet<uint>(muted ?? []); }
    }

    private async Task<List<string>> ReadListAsync(string key)
        => (await ReadAsync(key).ConfigureAwait(false)) is { Length: > 0 } json ? TryRead<List<string>>(json) ?? [] : [];

    private async Task<string?> ReadAsync(string key)
    {
        try { return await _storage.GetItemAsync(key).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Reading {Key} failed", key); return null; }
    }

    private async Task SaveAsync(string key, string value)
    {
        try { await _storage.SetItemAsync(key, value).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Saving {Key} failed", key); }
    }

    private static T? TryRead<T>(string json) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(json); }
        catch (JsonException) { return null; }
    }

    // ---- Browser ----

    // Returns true when support or permission changed.
    private bool Apply(NotificationEnv env)
    {
        var supported = env.Supported && env.Device != "ios";
        var changed = supported != IsSupported;
        IsSupported = supported;
        return SetPermission(env.Permission) || changed;
    }

    private bool SetPermission(string? answer)
    {
        var permission = answer is "granted" or "denied" ? answer : "default";
        if (permission == Permission) return false;
        Permission = permission;
        lock (_gate) { _sent = null; } // a revoked permission takes the browser's subscription with it: register from scratch
        return true;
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
        try { await work().ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogDebug(ex, "Notification work failed"); }
    }

    private void Raise() => OnChanged?.Invoke();

    public void Dispose()
    {
        if (!_running) return;
        _channels.OnChannelsChanged -= Sync;
        _identity.OnIdentityChanged -= OnIdentity;
        _sync.StatusesChanged -= Sync;
        _services.OnChanged -= OnServices;
        _services.AccessChanged -= OnAccessChanged;
        _services.Reconnected -= OnReconnected;
        _history.AskedLeasesAdded -= OnAskedLeases;
    }
}
