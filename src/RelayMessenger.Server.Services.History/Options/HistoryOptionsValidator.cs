using Microsoft.Extensions.Options;

namespace RelayMessenger.Server.Services.History.Options;

/// <summary>Start-up validation of <see cref="HistoryOptions"/> (<c>ValidateOnStart</c>).</summary>
public sealed class HistoryOptionsValidator : IValidateOptions<HistoryOptions>
{
    public ValidateOptionsResult Validate(string? name, HistoryOptions options)
        => options.PingIntervalSeconds is < 1 or > 60
            ? ValidateOptionsResult.Fail("History:PingIntervalSeconds must be between 1 and 60.")
            : ValidateOptionsResult.Success;
}
