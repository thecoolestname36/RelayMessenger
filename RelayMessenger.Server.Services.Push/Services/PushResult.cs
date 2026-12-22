namespace RelayMessenger.Server.Services.Push.Services;

/// <summary>A service's answer: a value, or a <see cref="PushFailure"/>.</summary>
public sealed record PushResult<T>(T? Value, PushFailure? Failure)
{
    public bool Ok => Failure is null;

    public static implicit operator PushResult<T>(T value) => new(value, null);

    public static implicit operator PushResult<T>(PushFailure failure) => new(default, failure);
}
