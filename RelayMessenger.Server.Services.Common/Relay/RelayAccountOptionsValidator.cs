using Microsoft.Extensions.Options;

namespace RelayMessenger.Server.Services.Common.Relay;

/// <summary>A module's relay account must be set: without it the relay refuses the module, so the host must not start half-working.</summary>
internal sealed class RelayAccountOptionsValidator : IValidateOptions<RelayAccountOptions>
{
    public ValidateOptionsResult Validate(string? name, RelayAccountOptions options)
    {
        var errors = new List<string>();
        var module = string.IsNullOrEmpty(name) ? "the module" : name;
        if (string.IsNullOrWhiteSpace(options.Username)) errors.Add($"The relay service account of {module} needs a Username.");
        if (string.IsNullOrWhiteSpace(options.Password)) errors.Add($"The relay service account of {module} needs a Password.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
