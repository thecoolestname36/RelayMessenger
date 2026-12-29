using System.Diagnostics.CodeAnalysis;

namespace RelayMessenger.Server.Services.History.Services;

/// <summary>A service answer: a value or a <see cref="HistoryFailure"/> (the services never touch HTTP).</summary>
public sealed class HistoryResult<T>
{
    private HistoryResult(T? value, HistoryFailure? failure) { Value = value; Failure = failure; }

    public T? Value { get; }
    public HistoryFailure? Failure { get; }

    [MemberNotNullWhen(true, nameof(Value))]
    [MemberNotNullWhen(false, nameof(Failure))]
    public bool IsOk => Failure is null;

    public static HistoryResult<T> Ok(T value) => new(value, null);
    public static HistoryResult<T> Fail(HistoryFailure failure) => new(default, failure);
}
