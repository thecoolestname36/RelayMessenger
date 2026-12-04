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

    /// <summary>File (relative to the content root) holding kept channels and, later, approvals and leases.</summary>
    public string StateFile { get; set; } = "leases.json";
}
