namespace RelayMessenger.Server.Services.Access.Services;

/// <summary>
/// A service's answer: a value, or an HTTP status with a <c>ServicesErrors</c> code the controller maps to a ProblemDetails.
/// <paramref name="Side"/>: with <c>side-taken</c>, the Broadcast side there is.
/// </summary>
internal sealed record Outcome<T>(T? Value, int Status = 200, string? Code = null, string? Side = null)
{
    public bool IsOk => Code is null;

    public static Outcome<T> Ok(T value) => new(value);

    public static Outcome<T> Fail(int status, string code, string? side = null) => new(default, status, code, side);
}
