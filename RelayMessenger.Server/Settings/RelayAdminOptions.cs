using Microsoft.Extensions.Logging;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Settings;

/// <summary>
/// Options section "RelayAdmin": the identities that may administer the relay. Public keys are not secret, so the list
/// can be committed. A lost admin key is handled by editing the list and restarting.
/// </summary>
public sealed class RelayAdminOptions
{
    public const string SectionName = "RelayAdmin";

    /// <summary>Base64 X25519 public keys (32 bytes each).</summary>
    public string[] AdminKeys { get; set; } = [];

    /// <summary>The valid keys, decoded. Entries that are not 32 bytes of base64 are logged and skipped.</summary>
    public IReadOnlyList<byte[]> ParseKeys(ILogger? logger = null)
    {
        var keys = new List<byte[]>();
        var buffer = new byte[RelayIdentityProof.KeyLength + 8];
        for (var i = 0; i < (AdminKeys?.Length ?? 0); i++)
        {
            var text = AdminKeys![i];
            if (string.IsNullOrWhiteSpace(text) || !Convert.TryFromBase64String(text.Trim(), buffer, out var written) || written != RelayIdentityProof.KeyLength)
            {
                // Never log the entry itself: it may be a private key pasted by mistake.
                logger?.LogWarning("RelayAdmin:AdminKeys[{Index}] is not a base64 X25519 public key (32 bytes); skipped.", i);
                continue;
            }
            keys.Add(buffer[..written]);
        }
        return keys;
    }
}
