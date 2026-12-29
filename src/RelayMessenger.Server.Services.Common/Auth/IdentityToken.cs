using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Auth;

/// <summary>
/// The identity bearer token: <c>key (32) | node (4) | expiry ms (8) | HMAC-SHA256 (32)</c>, base64url, under a secret made at
/// each start (a restart voids every token; the client proves again on any 401).
/// </summary>
internal sealed class IdentityToken(TimeProvider time)
{
    private const int KeyLength = 32;
    private const int SignedLength = KeyLength + 4 + 8;
    private const int TokenLength = SignedLength + 32;

    private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);

    public (string Token, long ExpiresAtMs) Issue(string keyBase64, uint node)
    {
        var raw = new byte[TokenLength];
        Convert.FromBase64String(keyBase64).CopyTo(raw, 0);
        BinaryPrimitives.WriteUInt32BigEndian(raw.AsSpan(KeyLength), node);
        var expires = (time.GetUtcNow() + ServicesLimits.TokenLifetime).ToUnixTimeMilliseconds();
        BinaryPrimitives.WriteInt64BigEndian(raw.AsSpan(KeyLength + 4), expires);
        HMACSHA256.HashData(_secret, raw.AsSpan(0, SignedLength)).CopyTo(raw.AsSpan(SignedLength));
        return (Base64Url.EncodeToString(raw), expires);
    }

    public bool TryValidate(string? token, out string key, out uint node)
    {
        key = "";
        node = 0;
        if (token is null || token.Length != Base64Url.GetEncodedLength(TokenLength) || !Base64Url.IsValid(token, out var length) || length != TokenLength)
            return false;
        var raw = new byte[TokenLength];
        Base64Url.DecodeFromChars(token, raw);
        var mac = HMACSHA256.HashData(_secret, raw.AsSpan(0, SignedLength));
        if (!CryptographicOperations.FixedTimeEquals(mac, raw.AsSpan(SignedLength))) return false;
        if (time.GetUtcNow().ToUnixTimeMilliseconds() >= BinaryPrimitives.ReadInt64BigEndian(raw.AsSpan(KeyLength + 4))) return false;
        key = Convert.ToBase64String(raw, 0, KeyLength);
        node = BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(KeyLength));
        return true;
    }
}
