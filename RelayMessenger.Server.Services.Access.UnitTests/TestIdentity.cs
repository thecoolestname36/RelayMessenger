using System.Security.Cryptography;
using Org.BouncyCastle.Math.EC.Rfc7748;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.Access.UnitTests;

/// <summary>An X25519 identity like a browser's.</summary>
internal sealed class TestIdentity
{
    public TestIdentity()
    {
        PrivateKey = RandomNumberGenerator.GetBytes(32);
        PublicKey = new byte[32];
        X25519.GeneratePublicKey(PrivateKey, 0, PublicKey, 0);
    }

    public byte[] PrivateKey { get; }
    public byte[] PublicKey { get; }
    public string Key => Convert.ToBase64String(PublicKey);
    public uint Node => MeshNodeNumber.FromPublicKey(PublicKey);

    public string Answer(string challengeBase64, string challengeId)
        => Convert.ToBase64String(RelayIdentityProof.Answer(RelayIdentityProof.LoginTo.Services, PrivateKey, Convert.FromBase64String(challengeBase64), challengeId)!);

    /// <summary>
    /// A different 32-byte key with the same node (CRC-32 is linear, so four chosen bytes fix the checksum): what a brute-forced
    /// collision would be. Not a real curve point, which is fine for a stored trusted key.
    /// </summary>
    public string CollidingKey()
    {
        var target = Node;
        var prefix = RandomNumberGenerator.GetBytes(28);
        var message = new byte[32];
        prefix.CopyTo(message, 0);
        var baseline = MeshNodeNumber.Crc32(message);
        var zero = MeshNodeNumber.Crc32(new byte[32]);
        var basis = new uint[32];
        for (var bit = 0; bit < 32; bit++)
        {
            var unit = new byte[32];
            unit[28 + bit / 8] = (byte)(1 << (bit % 8));
            basis[bit] = MeshNodeNumber.Crc32(unit) ^ zero;
        }
        // Solve sum(x_i * basis[i]) = target ^ baseline over GF(2).
        var want = target ^ baseline;
        var rows = basis.ToArray();
        var combo = Enumerable.Range(0, 32).Select(i => 1u << i).ToArray();
        for (var col = 0; col < 32; col++)
        {
            var pivot = Array.FindIndex(rows, col, r => (r >> col & 1) != 0);
            if (pivot < 0) continue;
            (rows[col], rows[pivot]) = (rows[pivot], rows[col]);
            (combo[col], combo[pivot]) = (combo[pivot], combo[col]);
            for (var r = 0; r < 32; r++)
                if (r != col && (rows[r] >> col & 1) != 0) { rows[r] ^= rows[col]; combo[r] ^= combo[col]; }
        }
        uint x = 0;
        for (var col = 0; col < 32; col++)
            if ((want >> col & 1) != 0) x ^= combo[col];
        for (var bit = 0; bit < 32; bit++)
            if ((x >> bit & 1) != 0) message[28 + bit / 8] |= (byte)(1 << (bit % 8));
        if (MeshNodeNumber.Crc32(message) != target) throw new InvalidOperationException("could not forge a colliding key");
        return Convert.ToBase64String(message);
    }
}
