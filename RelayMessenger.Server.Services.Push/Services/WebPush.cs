using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;

namespace RelayMessenger.Server.Services.Push.Services;

/// <summary>Payload encryption for Web Push (RFC 8291, the <c>aes128gcm</c> content coding of RFC 8188, one record).</summary>
public static class WebPush
{
    public const int PublicKeyLength = 65;
    public const int AuthLength = 16;
    private const int RecordSize = 4096;

    public static bool TryDecode(string? base64Url, int length, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(base64Url) || base64Url.Length > 2 * length || !Base64Url.IsValid(base64Url, out var decoded) || decoded != length) return false;
        bytes = Base64Url.DecodeFromChars(base64Url);
        return true;
    }

    /// <summary>A browser's <c>p256dh</c>: an uncompressed P-256 point, on the curve.</summary>
    public static bool IsSubscriberKey([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? p256dh)
    {
        if (!TryDecode(p256dh, PublicKeyLength, out var key) || key[0] != 0x04) return false;
        try { using var imported = Import(key); return true; }
        catch (CryptographicException) { return false; }
    }

    /// <summary>A message body for one subscription, with a fresh key pair and salt.</summary>
    public static byte[] Encrypt(byte[] plaintext, byte[] subscriberKey, byte[] auth)
    {
        using var sender = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return Encrypt(plaintext, subscriberKey, auth, sender, RandomNumberGenerator.GetBytes(16));
    }

    internal static byte[] Encrypt(byte[] plaintext, byte[] subscriberKey, byte[] auth, ECDiffieHellman sender, byte[] salt)
    {
        using var subscriber = Import(subscriberKey);
        var q = sender.ExportParameters(false).Q;
        byte[] senderKey = [0x04, .. q.X!, .. q.Y!];

        // RFC 8291 section 3.4: the shared secret and the auth secret give the input keying material of RFC 8188.
        var prk = sender.DeriveKeyFromHmac(subscriber.PublicKey, HashAlgorithmName.SHA256, auth);
        var ikm = HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, [.. "WebPush: info\0"u8, .. subscriberKey, .. senderKey]);
        var cek = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 16, salt, "Content-Encoding: aes128gcm\0"u8.ToArray());
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 12, salt, "Content-Encoding: nonce\0"u8.ToArray());

        byte[] record = [.. plaintext, 0x02]; // the delimiter of the last record
        var header = salt.Length + 4 + 1 + senderKey.Length;
        var body = new byte[header + record.Length + 16];
        salt.CopyTo(body, 0);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(salt.Length), RecordSize);
        body[salt.Length + 4] = (byte)senderKey.Length;
        senderKey.CopyTo(body, salt.Length + 5);
        using var aes = new AesGcm(cek, 16);
        aes.Encrypt(nonce, record, body.AsSpan(header, record.Length), body.AsSpan(header + record.Length));
        return body;
    }

    private static ECDiffieHellman Import(byte[] publicKey) => ECDiffieHellman.Create(new ECParameters
    {
        Curve = ECCurve.NamedCurves.nistP256,
        Q = new ECPoint { X = publicKey[1..33], Y = publicKey[33..] },
    });
}
