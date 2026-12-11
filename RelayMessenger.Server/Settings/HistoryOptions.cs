namespace RelayMessenger.Server.Settings;

/// <summary>Settings for the relay's opt-in history (appsettings section <see cref="SectionName"/>).</summary>
public sealed class HistoryOptions
{
    public const string SectionName = "History";

    /// <summary>Safety net for everything stored; when it is reached one packet is removed for each new one.</summary>
    public int MaxPackets { get; set; } = 50_000;

    /// <summary>Default of <see cref="MaxAccessRequests"/>.</summary>
    public const int DefaultMaxAccessRequests = 100;

    /// <summary>
    /// Optional. The most access requests waiting for the admin at once (memory only); when full a new identity's request
    /// is answered <c>busy</c>. Values below 1 are ignored (the default applies, with a warning), so a typo cannot silently
    /// switch requests off.
    /// </summary>
    public int MaxAccessRequests { get; set; } = DefaultMaxAccessRequests;

    /// <summary>
    /// Optional, off by default. When on, an <c>access.request</c> is approved at once, as an admin's approve would be: the
    /// identity is approved (by <see cref="AutoApprover"/>) and gets the lease it asked for. The asking session stays
    /// connected and may lease at once (its answer shows its own lease, which tells the client); the identity's other
    /// sessions reconnect as approved. Nothing waits for an admin; anyone who proves a key can then have the relay keep
    /// conversations.
    /// </summary>
    public bool AutoApproveAccessRequests { get; set; }

    /// <summary>What an automatic approval records as its approver (<c>by</c> in the state file).</summary>
    public const string AutoApprover = "auto";

    /// <summary>File (relative to the content root) holding kept channels and, later, approvals and leases.</summary>
    public string StateFile { get; set; } = "leases.json";
}
