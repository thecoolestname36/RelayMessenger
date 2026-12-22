using RelayMessenger.Server.Services.Common.Auth;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Access.Services;

namespace RelayMessenger.Server.Services.Access.Options;

/// <summary>Start-up validation of the <c>Access</c> section: a malformed admin key would silently lock an admin out, so it stops the host instead.</summary>
internal sealed class AccessOptionsValidator : IValidateOptions<AccessOptions>
{
    public ValidateOptionsResult Validate(string? name, AccessOptions options)
    {
        var errors = new List<string>();
        if (options.MaxAccessRequests < 1) errors.Add("Access:MaxAccessRequests must be at least 1.");
        for (var i = 0; i < (options.AdminKeys?.Length ?? 0); i++)
            // Never print the entry itself: it may be a private key pasted by mistake.
            if (IdentityKeys.Normalize(options.AdminKeys![i]) is null) errors.Add($"Access:AdminKeys[{i}] is not a base64 X25519 public key (32 bytes).");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
