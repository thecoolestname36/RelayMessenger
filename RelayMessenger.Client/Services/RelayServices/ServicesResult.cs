namespace RelayMessenger.Client.Services.RelayServices;

/// <summary>
/// The outcome of one Relay Services call; never an exception. <paramref name="Status"/> is the HTTP status, 0 when Services
/// could not be reached (offline, timeout, not configured). <paramref name="Code"/> is the ProblemDetails
/// <c>ServicesErrors</c> code of a refusal (e.g. <c>name-taken</c>), null on success. <paramref name="Side"/>: with <c>side-taken</c>,
/// the id of the Broadcast side there is.
/// </summary>
public sealed record ServicesResult(int Status, string? Code = null, string? Side = null)
{
    public bool Ok => Status is >= 200 and < 300;

    /// <summary>Services did not answer.</summary>
    public bool Unreachable => Status == 0;
}

/// <summary><see cref="ServicesResult"/> with the answer's body.</summary>
public sealed record ServicesResult<T>(T? Value, int Status, string? Code = null, string? Side = null)
{
    public bool Ok => Status is >= 200 and < 300;
    public bool Unreachable => Status == 0;
}
