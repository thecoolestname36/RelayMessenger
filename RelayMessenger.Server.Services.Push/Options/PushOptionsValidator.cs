using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Push.Services;

namespace RelayMessenger.Server.Services.Push.Options;

/// <summary>Checks <see cref="PushOptions"/> at startup (<c>ValidateOnStart</c>), after the VAPID key was generated if it was missing.</summary>
public sealed class PushOptionsValidator : IValidateOptions<PushOptions>
{
    public static bool IsValidSubject(string? subject)
        => subject is not null &&
           ((subject.StartsWith("mailto:", StringComparison.Ordinal) && subject.Length > "mailto:".Length) ||
            (subject.StartsWith("https://", StringComparison.Ordinal) && subject.Length > "https://".Length));

    public ValidateOptionsResult Validate(string? name, PushOptions options)
    {
        var failures = new List<string>();
        if (!IsValidSubject(options.VapidSubject)) failures.Add("Push:VapidSubject must be a mailto: or https: address.");
        var key = options.Vapid?.PrivateKey ?? "";
        if (key.Length == 0) failures.Add("Push:Vapid:PrivateKey is missing.");
        else if (Vapid.Load(key, options.VapidSubject ?? "") is null)
            failures.Add("Push:Vapid:PrivateKey is not a P-256 private key (32 bytes, base64url). Restore the right one: a new key voids every subscription.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
