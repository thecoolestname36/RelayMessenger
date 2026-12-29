using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.Common.Storage;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.Common.Relay;

/// <summary>
/// The X25519 key pair with which Relay Services logs in to the relay, the same one for every module's connection. The relay has the public half
/// in its settings (<c>RelayServices:PublicKey</c>). The private half never leaves this host: it is <c>Services:PrivateKey</c>, or else the file
/// <see cref="FileName"/> in <c>Services:StateDirectory</c>, made at the first start and readable by the service's account only.
/// </summary>
internal sealed class RelayKey
{
    public const string FileName = "relay.key";

    private RelayKey(byte[] privateKey)
    {
        PrivateKey = privateKey;
        PublicKey = RelayIdentityProof.PublicKeyOf(privateKey);
    }

    public byte[] PrivateKey { get; }
    public byte[] PublicKey { get; }

    /// <summary>Tests: the pair of a private key. The host reads or makes its own (<see cref="Load"/>).</summary>
    internal static RelayKey FromPrivate(byte[] privateKey) => new(privateKey);

    /// <summary>
    /// Throws (the host refuses to start) on a setting or a file that is no key: a new one in its place would lock Relay Services out of the
    /// relay, and nobody would know why. Never prints the private half.
    /// </summary>
    public static RelayKey Load(string? setting, string path, ILogger log)
    {
        RelayKey key;
        if (!string.IsNullOrWhiteSpace(setting))
            key = Read(setting) ?? throw new InvalidOperationException("Services:PrivateKey is not a base64 X25519 private key (32 bytes).");
        else if (File.Exists(path))
            key = Read(File.ReadAllText(path)) ?? throw new InvalidOperationException($"{path} is not a base64 X25519 private key (32 bytes). Restore it, or delete it for a new one and give the relay its public key.");
        else
        {
            key = new RelayKey(RandomNumberGenerator.GetBytes(RelayIdentityProof.KeyLength));
            AtomicFile.Write(path, Convert.ToBase64String(key.PrivateKey) + "\n");
            log.LogInformation("Made a key pair for the relay ({Path}).", path);
        }
        log.LogInformation("Relay Services logs in to the relay with this public key; the relay needs it as RelayServices:PublicKey: {PublicKey}", Convert.ToBase64String(key.PublicKey));
        return key;
    }

    private static RelayKey? Read(string text)
    {
        var bytes = new byte[RelayIdentityProof.KeyLength];
        return Convert.TryFromBase64String(text.Trim(), bytes, out var length) && length == bytes.Length ? new RelayKey(bytes) : null;
    }
}
