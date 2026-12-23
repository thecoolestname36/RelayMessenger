using Microsoft.Extensions.Options;

namespace RelayMessenger.Server.Services.Common.Options;

/// <summary>Start-up validation of the <c>Services</c> section (<c>ValidateOnStart</c>): a bad value stops the host with a clear message.</summary>
internal sealed class ServicesOptionsValidator : IValidateOptions<ServicesOptions>
{
    public ValidateOptionsResult Validate(string? name, ServicesOptions options)
    {
        var errors = new List<string>();
        if (!Uri.TryCreate(options.RelayUrl, UriKind.Absolute, out var relay) || relay.Scheme is not ("ws" or "wss"))
            errors.Add("Services:RelayUrl must be the relay's endpoint for Relay Services, ws(s)://host:5002/msh.");
        if (string.IsNullOrWhiteSpace(options.Region) || options.Region.AsSpan().IndexOfAny("/+#") >= 0)
            errors.Add("Services:Region is the root topic after msh/ (for example US): it is required and cannot hold / + or #.");
        if (string.IsNullOrWhiteSpace(options.StateDirectory)) errors.Add("Services:StateDirectory is required.");
        for (var i = 0; i < (options.AllowedOrigins?.Length ?? 0); i++)
            if (string.IsNullOrWhiteSpace(options.AllowedOrigins![i])) errors.Add($"Services:AllowedOrigins[{i}] is empty.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
