using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Common.Auth;

namespace RelayMessenger.Server.Services.Access.Options;

/// <summary>Start-up validation of the <c>Access</c> section: a malformed admin key would silently lock an admin out, so it stops the host instead.</summary>
internal sealed class AccessOptionsValidator : IValidateOptions<AccessOptions>
{
    public ValidateOptionsResult Validate(string? name, AccessOptions options)
    {
        var errors = new List<string>();
        if (options.MaxApprovalRequests < 1) errors.Add("Access:MaxApprovalRequests must be at least 1.");
        // Never print a value: this one is a secret, and an entry below may be a private key pasted by mistake.
        if ((options.RelayKey ?? "").Any(c => c is <= ' ' or > '~')) errors.Add("Access:RelayKey must be printable ASCII without spaces.");
        for (var i = 0; i < (options.AdminKeys?.Length ?? 0); i++)
            if (IdentityKeys.Normalize(options.AdminKeys![i]) is null) errors.Add($"Access:AdminKeys[{i}] is not a base64 X25519 public key (32 bytes).");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
