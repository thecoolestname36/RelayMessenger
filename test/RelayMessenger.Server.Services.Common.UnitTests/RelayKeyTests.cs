using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.Common.UnitTests;

/// <summary>The key pair with which Relay Services logs in to the relay: made once, kept, and never replaced by itself.</summary>
public sealed class RelayKeyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("relay-key-").FullName;
    private string File_ => Path.Combine(_dir, RelayKey.FileName);

    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class Lines : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> All { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => All.Add(formatter(state, exception));
    }

    [Fact]
    public void TheFirstStart_MakesIt_ForItsOwnerOnly_AndTheNextOnesKeepIt()
    {
        var log = new Lines();
        var made = RelayKey.Load("", File_, log);
        Assert.True(File.Exists(File_));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(File_));
        Assert.Equal(made.PublicKey, RelayKey.Load(null, File_, log).PublicKey);
        Assert.NotEqual(made.PublicKey, RelayKey.Load("", File_ + "2", log).PublicKey);

        // Every start says the public half, for the relay's settings, and never the private one.
        Assert.Equal(2, log.All.Count(l => l.Contains(Convert.ToBase64String(made.PublicKey))));
        Assert.DoesNotContain(log.All, l => l.Contains(Convert.ToBase64String(made.PrivateKey)));
    }

    [Fact]
    public void ASetting_WinsOverTheFile_AndMakesNone()
    {
        var key = RelayKey.FromPrivate([.. Enumerable.Range(1, 32).Select(i => (byte)i)]);
        Assert.Equal(key.PublicKey, RelayKey.Load(" " + Convert.ToBase64String(key.PrivateKey) + "\n", File_, new Lines()).PublicKey);
        Assert.False(File.Exists(File_));
    }

    [Fact]
    public void WhatIsNoKey_StopsTheStart_AndIsNotReplaced()
    {
        foreach (var junk in new[] { "junk", "", Convert.ToBase64String(new byte[31]) })
        {
            File.WriteAllText(File_, junk);
            Assert.Contains(File_, Assert.Throws<InvalidOperationException>(() => RelayKey.Load("", File_, new Lines())).Message);
            Assert.Equal(junk, File.ReadAllText(File_));
        }
        var ex = Assert.Throws<InvalidOperationException>(() => RelayKey.Load("a-secret-typo", File_, new Lines()));
        Assert.Contains("Services:PrivateKey", ex.Message);
        Assert.DoesNotContain("a-secret-typo", ex.Message);
    }

    /// <summary>
    /// The throwaway pair of the Development settings. Its public half was read from the private one with openssl, as
    /// <c>scripts/release-services.sh --key</c> does it, so what that prints is what Relay Services shows the relay.
    /// </summary>
    [Fact]
    public void ThePublicHalf_IsTheOneOpensslReads()
        => Assert.Equal("2vy94FanAjh6O2a0Qn1TE4GF3OEP1o/eidAyfiRXy3o=", Convert.ToBase64String(RelayIdentityProof.PublicKeyOf("relaymessenger-dev-throwaway-key"u8)));

    // ---- What else is derived from it ----

    [Fact]
    public void ASecret_IsTheSameAfterARestart_AndAnotherForEveryPurposeAndEveryKey()
    {
        var key = RelayKey.Load("", File_, new Lines());
        var made = new ServerSecrets(key).For("purpose/v1");
        Assert.Equal(32, made.Length);
        Assert.Equal(made, new ServerSecrets(RelayKey.Load("", File_, new Lines())).For("purpose/v1"));
        Assert.NotEqual(made, new ServerSecrets(key).For("purpose/v2"));
        Assert.NotEqual(made, new ServerSecrets(RelayKey.Load("", File_ + "2", new Lines())).For("purpose/v1"));
        Assert.NotEqual(made, key.PrivateKey);
        Assert.ThrowsAny<ArgumentException>(() => new ServerSecrets(key).For(" "));
    }
}
