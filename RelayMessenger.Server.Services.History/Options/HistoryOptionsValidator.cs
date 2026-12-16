using Microsoft.Extensions.Options;

namespace RelayMessenger.Server.Services.History.Options;

/// <summary>Start-up validation of <see cref="HistoryOptions"/> (<c>ValidateOnStart</c>).</summary>
public sealed class HistoryOptionsValidator : IValidateOptions<HistoryOptions>
{
    public ValidateOptionsResult Validate(string? name, HistoryOptions options)
    {
        var errors = new List<string>();
        if (options.MaxPackets < 1) errors.Add("History:MaxPackets must be at least 1.");
        if (options.PingIntervalSeconds is < 1 or > 60) errors.Add("History:PingIntervalSeconds must be between 1 and 60.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
