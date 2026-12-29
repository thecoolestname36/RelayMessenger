using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Asn1.Nist;

namespace RelayMessenger.Server.Services.Push.Services;

/// <summary>The VAPID key pair (P-256): signs the short-lived JWT that identifies this server to a push service.</summary>
public sealed class Vapid
{
    private readonly ECDsa _key;
    private readonly string _subject;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, (string Header, DateTimeOffset Expires)> _cache = new();

    private Vapid(ECDsa key, byte[] publicKey, string subject, TimeProvider time)
    {
        _key = key;
        _subject = subject;
        _time = time;
        PublicKey = Base64Url.EncodeToString(publicKey);
    }

    /// <summary>The key a browser passes to <c>pushManager.subscribe</c> (uncompressed point, base64url).</summary>
    public string PublicKey { get; }

    public static string GeneratePrivateKey()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return Base64Url.EncodeToString(key.ExportParameters(true).D);
    }

    /// <summary>From the 32-byte private key in base64url; null if it is not one.</summary>
    public static Vapid? Load(string privateKey, string subject, TimeProvider? time = null)
    {
        if (!WebPush.TryDecode(privateKey, 32, out var d)) return null;
        var curve = NistNamedCurves.GetByName("P-256");
        var scalar = new Org.BouncyCastle.Math.BigInteger(1, d);
        if (scalar.SignValue == 0 || scalar.CompareTo(curve.N) >= 0) return null;
        var publicKey = curve.G.Multiply(scalar).Normalize().GetEncoded(false);
        var key = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = d,
            Q = new ECPoint { X = publicKey[1..33], Y = publicKey[33..] },
        });
        return new Vapid(key, publicKey, subject, time ?? TimeProvider.System);
    }

    /// <summary>The <c>Authorization</c> header value for one push service (<paramref name="audience"/> = its origin); reused for ~6 h.</summary>
    public string Authorization(string audience)
    {
        var now = _time.GetUtcNow();
        if (_cache.TryGetValue(audience, out var hit) && hit.Expires > now) return hit.Header;
        var header = Base64Url.EncodeToString("""{"typ":"JWT","alg":"ES256"}"""u8);
        var claims = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(
            new { aud = audience, exp = now.AddHours(12).ToUnixTimeSeconds(), sub = _subject }));
        byte[] signature;
        lock (_key) signature = _key.SignData(Encoding.ASCII.GetBytes($"{header}.{claims}"), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var value = $"vapid t={header}.{claims}.{Base64Url.EncodeToString(signature)}, k={PublicKey}";
        _cache[audience] = (value, now.AddHours(6));
        return value;
    }
}
