using System.Security.Cryptography;
using System.Text;

namespace RelayMessenger.Server.Services.Common.Relay;

/// <summary>
/// Secrets of this server's own, for what it signs and recognises later, also after a restart. Each is derived from the key pair of Relay Services
/// (<see cref="RelayKey"/>), so there is no second secret to keep: a new key pair makes new ones, and nothing signed before is good any more.
/// </summary>
public interface IServerSecrets
{
    /// <summary>32 bytes for one purpose, the same as long as the key pair is. Two labels have nothing to do with each other.</summary>
    byte[] For(string label);
}

internal sealed class ServerSecrets(RelayKey key) : IServerSecrets
{
    public byte[] For(string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, key.PrivateKey, 32, info: Encoding.UTF8.GetBytes(label));
    }
}
