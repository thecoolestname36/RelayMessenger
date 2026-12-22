using System.Security.Cryptography;
using Org.BouncyCastle.Math.EC.Rfc7748;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.Common.UnitTests;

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
}

internal sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}

internal static class Wait
{
    /// <summary>Polls until <paramref name="condition"/> holds; fails the test after ten seconds.</summary>
    public static async Task UntilAsync(Func<bool> condition, string what)
    {
        for (var i = 0; i < 500; i++)
        {
            if (condition()) return;
            await Task.Delay(20);
        }
        Assert.Fail("Timed out waiting for " + what);
    }
}
