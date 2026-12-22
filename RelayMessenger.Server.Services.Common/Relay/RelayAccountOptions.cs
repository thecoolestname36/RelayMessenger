namespace RelayMessenger.Server.Services.Common.Relay;

/// <summary>
/// A module's read-only service account on the relay (<c>{Module}:Relay</c>; the relay lists it under
/// <c>RelayAuth:Services</c>). Never the device login: that would make Services a radio that can publish.
/// </summary>
public sealed class RelayAccountOptions
{
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
}
