using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Challenges;

/// <summary>
/// Stateless identity challenges, valid one minute: the id is <c>expiry (8) | random (16) | HMAC (16)</c>, and the one-time
/// key and nonce are derived from it with a secret made at each start, so nothing is stored per request (the push POC's <c>Challenges</c>).
/// </summary>
internal sealed class IdentityChallenges(TimeProvider time) : IIdentityChallenges
{
    private const int SignedLength = 24;
    private const int IdLength = SignedLength + 16;
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);

    private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);

    public ChallengeResponse Create()
    {
        var raw = new byte[IdLength];
        BinaryPrimitives.WriteInt64BigEndian(raw, (time.GetUtcNow() + Lifetime).ToUnixTimeMilliseconds());
        RandomNumberGenerator.Fill(raw.AsSpan(8, 16));
        HMACSHA256.HashData(_secret, raw.AsSpan(0, SignedLength)).AsSpan(0, IdLength - SignedLength).CopyTo(raw.AsSpan(SignedLength));
        var id = Base64Url.EncodeToString(raw);
        return new ChallengeResponse(id, Convert.ToBase64String(Derive(id).Challenge));
    }

    public OpenedChallenge? Open(string? id)
    {
        var raw = new byte[IdLength];
        if (id is null || id.Length != Base64Url.GetEncodedLength(IdLength) || !Base64Url.IsValid(id, out var length) || length != IdLength) return null;
        Base64Url.DecodeFromChars(id, raw);
        var mac = HMACSHA256.HashData(_secret, raw.AsSpan(0, SignedLength)).AsSpan(0, IdLength - SignedLength);
        if (!CryptographicOperations.FixedTimeEquals(mac, raw.AsSpan(SignedLength))) return null;
        if (time.GetUtcNow().ToUnixTimeMilliseconds() >= BinaryPrimitives.ReadInt64BigEndian(raw)) return null;
        var (priv, challenge) = Derive(id);
        return new OpenedChallenge(priv, challenge);
    }

    private (byte[] OneTimePrivateKey, byte[] Challenge) Derive(string id)
    {
        var priv = HMACSHA256.HashData(_secret, Encoding.UTF8.GetBytes("otk" + id));
        var challenge = new byte[RelayIdentityProof.ChallengeLength];
        Org.BouncyCastle.Math.EC.Rfc7748.X25519.ScalarMultBase(priv, 0, challenge, 0); // X25519 clamps the scalar itself
        HMACSHA256.HashData(_secret, Encoding.UTF8.GetBytes("nonce" + id)).CopyTo(challenge, RelayIdentityProof.KeyLength);
        return (priv, challenge);
    }
}
