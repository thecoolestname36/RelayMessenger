using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Shared.UnitTests;

/// <summary>
/// A Direct channel's keys, certificate, signature and seal (docs/conversation-modes-plan.md §5.2, §5.3). The pinned values were
/// computed independently with Node's crypto (OpenSSL): <c>hkdfSync('sha256', …, 32)</c> with an empty salt, <c>sign(null, …)</c> with the
/// Ed25519 key of the seed, <c>createCipheriv('aes-256-ccm', …)</c>. HKDF, Ed25519 and AES-CCM with a given nonce are deterministic, so
/// both implementations must give the same bytes.
/// </summary>
public class DirectChannelTests
{
    private const uint Id = 0x01020304;
    private static readonly byte[] Psk = Convert.FromHexString("000102030405060708090a0b0c0d0e0f");
    private static readonly DirectChannelKey Hikers = DirectChannelKeys.Derive("Hikers", Psk);
    private static readonly byte[] Content = "{\"text\":\"hi\"}"u8.ToArray();

    [Theory]
    [InlineData("000102030405060708090a0b0c0d0e0f", "Hikers", // 16-byte key
        "e64f84563cb8f311f30055014493583975ee3cc3a9298c60889ae283da7c12c2", "dc197b10a274657bad3612ff31f82d13ba6e8eda294b1430ea741da23394390b",
        "99bb330226a4b8044fad80517f93c71f2d25cb14014e6972a70f921ec27ec7a1", "64dd86f2a965393ea5e1f0d22d65f4c6f929d200712a9df8ce9fbbbbe642fae2",
        "DTc69nZzff8k1hNImL5qeJIMT0tHFRvRWrAi2CCl+Rizy9WZhLqm5l4lr40YjfNIFaj9Ioz0RjmGIqBiKDWYDQ==",
        "5HPLhKQg7M/HcSJp0c/T4Lp2OCoJJEW+0mZqrFCgp3wRYneXN12ySwjYzkUVNiar5SIypD4o5TlM/2Pw5vESCA==",
        "0104030201a0a1a2a3a4a5a6a7a8a9aaabacfd8b780f7b4814d58808719fb3fd1eb725c1566ef702d386b8d04b2800")]
    [InlineData("000102030405060708090a0b0c0d0e0f", "Ridge", // same key, another name
        "1a468888d0a7d6129dacbb9e456b1398138f4e68c254adaee855f7ea93a00701", "490804a1f887811c50ff44d313c43172e169b0d7388526557949b247180d6576",
        "fb1f2aee520521dd161372477e97b8c1b112e34ef084191fdb65bcfaed686251", "5a9a1696ddc6e604851b1178c59c52fa541a9f50577e806f108373f0444dec02",
        "eV1Vrv02FSWg+izGsUW3SS9biLztcmQRoz9yID4EggZr79inm5Xk4gnPEmBCZM+TxdD4CzdkKibjE18TyI7ZBg==",
        "O7nGwP+SoxrTjT7QHoCUu02i6U2o7b3jWYWBlt6BcAJe9CumWv9Uw8uRwHmjO9j3XRZ7kvIn1jINENyZJNGmAA==",
        "0104030201a0a1a2a3a4a5a6a7a8a9aaabacfa79c92b35b99aea8d0f97430f606f58a220afab7ec3cd54a29a06f451")]
    [InlineData("000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f", "Hikers", // 32-byte key
        "7364e23fce2787ad2c9dcdda06634e8948fb697939e632d9390fa09fab980b9d", "288b305c689cfcd7c7f45e77185ea586993e196bcb7c378cb8bc1a80fab138b5",
        "f4dece738e0fbc8760c1263f18861677198fdc2cddf06c94e9d8549b0b0e5e17", "77cc3c89259f4ca8e5a77461b9d8f4421a7b80c4041411c58d6484a9443e9224",
        "ibfxfENWjSciwtLsi/MTsktrtZF4BD4ySIqDy09t4fvCvvu57xjKuXXzaI0DoJa/BxY1oQSkattKSgqtGM4mAQ==",
        "jM2Si3rxUPytMCdfmTaMxEhP65uwdQ1sksTsFSsCpXl00PM398ZKHT8toFT2wCnQt/K1wnaf3wpY321KPBzuDQ==",
        "0104030201a0a1a2a3a4a5a6a7a8a9aaabacea8e4aa2d73494dece726cff5eca5473e7c277553303ec5fefd07ffc8b")]
    [InlineData("d4f1bb3a20290759f0bcffabcf4e6901", "LongFast", // default key
        "b3fe69244bcb1cfdf93b86d198eb2a8479ccd1752c1b4ba305d2b680d0461586", "abe103c439aaa8f73a70dc193d567b4e982d58a6de933fea94c2027581304aac",
        "9315cddc1e24a06c253b330c44acbc97026dc82f5611382b491f76cb97bdb935", "01d66ad81e58d41852f087c47cd6fff32f538cef5f5d6eb8497523b3131a8b3c",
        "DMMXQOalp697iA10Hu6IaBvQJqqzwyvgKJZvtXx4FsAKmdB05qJI9xIK7kgCAJzEL+vozkZT+k2DcJ3T+jxNCw==",
        "3cJiHWxM2+wtiUb5QICBrxif68hN4SMjaATTjfS9Kpat5ePbaPQJqTsI1ywlXgS7L1dWdFihJrROh2uJxrFbCA==",
        "0104030201a0a1a2a3a4a5a6a7a8a9aaabac493659a54f27c15a9171a7c908108247c77da5c5d3b13bc03e0aded56e")]
    [InlineData("", "Open", // no key
        "6a07aaa9e8b03ab3da966ae80da0f7d329b32342616a32321443e93a3f683e73", "c40d7660f8f89facdc3a536e7af1b0781702cfbc37984484aa5bec5e2497bac5",
        "2d784aeb44f819e6545cfef0bafa08add9ae88bb6263434b567801d1decb76df", "5e727f176a769a535d7303f1d35122871ada8af1f8ecc780d097540c214454fa",
        "D6j+/dRPNTCW30xeMgBCo8tfjPChUoA07eGdbAkQDkd/u/4f1X+CQr2bbuNTwc/TN/a4IR2lPhGckUlctDIIAQ==",
        "kApUeu+I6WtAIHptHvU3VYjC8XwRrPHBa5j7OPR12fzoqwxqf8Yv1yZO3A5Yqf9hsocB3K05OYczi4UFndaiCw==",
        "0104030201a0a1a2a3a4a5a6a7a8a9aaabac8f21ae23503a572e26609fd7a777769998866eea62b69e0c83ac64024f")]
    [InlineData("000102030405060708090a0b0c0d0e0f", "Café", // name beyond ASCII
        "468c27e7810c0fe3da8ef8ebda8b2f97c5350615f489259b2e8ca1ceab7e99f3", "30cbf65eeee6665eb408ca0269771e68e2909ce842776da581864d7e20b326e9",
        "767ddf93fe9fd97da76cc8c7709263af8ca01b9c2b633cfa9d0a57ae5e90b653", "af8f736d7c6a67e9c7fa41578c3d46ccf6bcb89c34c4ea15660eac88be7dff43",
        "9S6Hv39/ToIJ1VmmB5xxdKc9ln6RJiWw7uMkdwUMbawF9YitRexb8vheaNLis+aYem54iLnEyZacT5bUEtwvBw==",
        "J5HSQMZKZONtYmqCZRp+7Vcqdam58LVMcm5UwqVST9m0uIH8Ru8GQCdWYUobi9zoqmk90Swhb+/mo7GvRjzTAw==",
        "0104030201a0a1a2a3a4a5a6a7a8a9aaabac8df860118bcb927cd2bcc495cd3ca02cbb6a66cd0969a4e78bdb9a7595")]
    public void PinnedVectors_SecretKeysCertificateTextSignatureAndSeal(string psk, string name, string secret, string seed, string sealing,
        string channelId, string certificate, string text, string payload)
    {
        var key = DirectChannelKeys.Derive(name, Convert.FromHexString(psk));
        Assert.Equal(secret, Convert.ToHexStringLower(key.Secret));
        Assert.Equal(seed, Convert.ToHexStringLower(key.PrivateKey));
        Assert.Equal(sealing, Convert.ToHexStringLower(key.SealingKey));
        Assert.Equal(channelId, key.ChannelId);
        Assert.Equal(certificate, Convert.ToBase64String(DirectChannelKeys.SignMember(key, TestKeys.Alice)));
        Assert.Equal(text, Convert.ToBase64String(DirectChannelKeys.SignText(key, TestKeys.Alice, Id, name)));

        var topic = WebTopic.ForChannel(WebTopic.Text, key.ChannelId, TestKeys.Alice);
        var nonce = Enumerable.Range(0xa0, WebMessage.NonceLength).Select(i => (byte)i).ToArray();
        Assert.Equal(payload, Convert.ToHexStringLower(WebMessage.SealForChannel(key.SealingKey, topic, Id, Content, nonce)));
        Assert.Equal(Content, WebMessage.OpenForChannel(key.SealingKey, topic, Convert.FromHexString(payload)));

        Assert.True(DirectChannel.VerifyMember(channelId, TestKeys.Alice, Convert.FromBase64String(certificate)));
        Assert.True(ChannelSignature.VerifyText(key.PublicKey, TestKeys.Alice, Id, name, Convert.FromBase64String(text)));
    }

    [Fact]
    public void TwoNamesOnOneKey_AndTwoKeysUnderOneName_AreDifferentChannels()
    {
        Assert.Equal(Hikers.ChannelId, DirectChannelKeys.Derive("Hikers", Psk).ChannelId);
        var ridge = DirectChannelKeys.Derive("Ridge", Psk);
        Assert.NotEqual(Hikers.ChannelId, ridge.ChannelId);
        Assert.NotEqual(Hikers.SealingKey, ridge.SealingKey);
        Assert.NotEqual(Hikers.ChannelId, DirectChannelKeys.Derive("Hikers", [.. Psk, .. Psk]).ChannelId);
        Assert.NotEqual(Hikers.ChannelId, DirectChannelKeys.Derive("Hikers", []).ChannelId);
    }

    [Fact]
    public void ACertificate_IsForOneMemberAndOneChannel()
    {
        var certificate = DirectChannelKeys.SignMember(Hikers, TestKeys.Alice);
        Assert.True(DirectChannel.VerifyMember(Hikers.ChannelId, TestKeys.Alice, certificate));
        Assert.False(DirectChannel.VerifyMember(Hikers.ChannelId, TestKeys.Bob, certificate)); // copied
        Assert.False(DirectChannel.VerifyMember(DirectChannelKeys.Derive("Ridge", Psk).ChannelId, TestKeys.Alice, certificate)); // another channel
        certificate[7] ^= 1;
        Assert.False(DirectChannel.VerifyMember(Hikers.ChannelId, TestKeys.Alice, certificate));
    }

    [Fact]
    public void ACertificate_OfOneSideOfAChannel_IsWorthNothingOnTheOther()
    {
        var broadcastKey = ChannelSigner.Derive(Psk)!;
        var direct = DirectChannelKeys.SignMember(Hikers, TestKeys.Alice);
        var broadcast = ChannelSigner.SignMember(broadcastKey, TestKeys.Alice, "Hikers");
        Assert.False(DirectChannel.VerifyMember(Hikers.ChannelId, TestKeys.Alice, broadcast));
        Assert.False(ChannelSignature.VerifyMember(broadcastKey.PublicKey, TestKeys.Alice, "Hikers", direct));
        // Not for want of the right key alone: the labels keep the two apart under one key as well.
        Assert.False(ChannelSignature.VerifyMember(Hikers.PublicKey, TestKeys.Alice, "Hikers", direct));
        Assert.False(DirectChannel.VerifyMember(broadcastKey.KeyId, TestKeys.Alice, broadcast));
        // Nor is a text signature a certificate.
        Assert.False(DirectChannel.VerifyMember(Hikers.ChannelId, TestKeys.Alice, DirectChannelKeys.SignText(Hikers, TestKeys.Alice, Id, "Hikers")));
    }

    [Fact]
    public void ATextSignature_CoversTheSenderThePacketAndTheName()
    {
        var text = DirectChannelKeys.SignText(Hikers, TestKeys.Alice, Id, "Hikers");
        Assert.True(ChannelSignature.VerifyText(Hikers.PublicKey, TestKeys.Alice, Id, "Hikers", text));
        Assert.False(ChannelSignature.VerifyText(Hikers.PublicKey, TestKeys.Bob, Id, "Hikers", text));
        Assert.False(ChannelSignature.VerifyText(Hikers.PublicKey, TestKeys.Alice, Id + 1, "Hikers", text));
        Assert.False(ChannelSignature.VerifyText(Hikers.PublicKey, TestKeys.Alice, Id, "Hiker", text));
        Assert.False(ChannelSignature.VerifyText(DirectChannelKeys.Derive("Ridge", Psk).PublicKey, TestKeys.Alice, Id, "Hikers", text));
    }

    [Fact]
    public void AMemberProof_RoundTrips_AndNothingElseReads()
    {
        var certificate = DirectChannelKeys.SignMember(Hikers, TestKeys.Alice);
        var proof = DirectChannel.MemberProof(Hikers.ChannelId, certificate);
        Assert.Equal($"{Hikers.ChannelId}:{Convert.ToBase64String(certificate)}", proof);
        Assert.Equal(DirectChannel.MaxMemberProofLength, proof.Length);
        Assert.True(DirectChannel.TryParseMemberProof(proof, out var channelId, out var read));
        Assert.Equal(Hikers.ChannelId, channelId);
        Assert.Equal(certificate, read);
        foreach (var bad in new[] { null, "", proof[1..], proof + "=", proof.Replace(':', ';'), proof.ToUpperInvariant(), new string(':', proof.Length) })
            Assert.False(DirectChannel.TryParseMemberProof(bad, out _, out _));
    }

    [Fact]
    public void TheChecks_NeverThrowForBadInput()
    {
        var certificate = DirectChannelKeys.SignMember(Hikers, TestKeys.Alice);
        Assert.False(DirectChannel.VerifyMember(null, TestKeys.Alice, certificate));
        Assert.False(DirectChannel.VerifyMember("nope", TestKeys.Alice, certificate));
        Assert.False(DirectChannel.VerifyMember(ChannelKeyId.Keyless, TestKeys.Alice, certificate));
        Assert.False(DirectChannel.VerifyMember(Hikers.ChannelId, TestKeys.Alice.AsSpan(1), certificate));
        Assert.False(DirectChannel.VerifyMember(Hikers.ChannelId, TestKeys.Alice, []));
    }

    [Fact]
    public void ASealedMessage_OpensOnlyUnderItsTopicItsIdAndItsChannelsKey()
    {
        var topic = WebTopic.ForChannel(WebTopic.Text, Hikers.ChannelId, TestKeys.Alice);
        var payload = WebMessage.SealForChannel(Hikers.SealingKey, topic, Id, Content);
        Assert.Equal(Content, WebMessage.OpenForChannel(Hikers.SealingKey, topic, payload));
        Assert.NotEqual(payload, WebMessage.SealForChannel(Hikers.SealingKey, topic, Id, Content)); // a new nonce each time

        var ridge = DirectChannelKeys.Derive("Ridge", Psk);
        Assert.Null(WebMessage.OpenForChannel(ridge.SealingKey, topic, payload));
        Assert.Null(WebMessage.OpenForChannel(Hikers.SealingKey, WebTopic.ForChannel(WebTopic.React, Hikers.ChannelId, TestKeys.Alice), payload)); // another kind
        Assert.Null(WebMessage.OpenForChannel(Hikers.SealingKey, WebTopic.ForChannel(WebTopic.Text, Hikers.ChannelId, TestKeys.Bob), payload)); // another sender
        Assert.Null(WebMessage.OpenForChannel(Hikers.SealingKey, WebTopic.ForChannel(WebTopic.Text, ridge.ChannelId, TestKeys.Alice), payload)); // another channel
        for (var i = 0; i < payload.Length; i++)
        {
            var changed = (byte[])payload.Clone();
            changed[i] ^= 1;
            Assert.Null(WebMessage.OpenForChannel(Hikers.SealingKey, topic, changed));
        }
        Assert.Null(WebMessage.OpenForChannel(new byte[5], topic, payload));
        Assert.Null(WebMessage.OpenForChannel(Hikers.SealingKey, null!, payload));
    }

    [Fact]
    public void AChannelsKeyAndAPairsKey_NeverStandInForEachOther()
    {
        var alice = Enumerable.Repeat((byte)0x11, 32).ToArray();
        var channel = WebTopic.ForChannel(WebTopic.Text, Hikers.ChannelId, TestKeys.Alice);
        var message = WebTopic.ForMessage(WebTopic.Text, TestKeys.Bob, TestKeys.Alice);
        Assert.Null(WebMessage.Open(alice, message, WebMessage.SealForChannel(Hikers.SealingKey, channel, Id, Content)));
        Assert.Null(WebMessage.Open(alice, channel, WebMessage.SealForChannel(Hikers.SealingKey, channel, Id, Content)));
        Assert.Null(WebMessage.OpenForChannel(Hikers.SealingKey, message, WebMessage.Seal(alice, message, Id, Content)));
        Assert.Throws<ArgumentException>(() => WebMessage.Seal(alice, channel, Id, Content));
        Assert.Throws<ArgumentException>(() => WebMessage.SealForChannel(Hikers.SealingKey, message, Id, Content));
        Assert.Throws<ArgumentException>(() => WebMessage.SealForChannel(new byte[31], channel, Id, Content));
    }

    [Fact]
    public void ANodeInfoQuestion_IsAnEmptyOne()
    {
        var alice = Enumerable.Repeat((byte)0x11, 32).ToArray();
        var topic = WebTopic.ForMessage(WebTopic.NodeInfo, TestKeys.Bob, TestKeys.Alice);
        Assert.Empty(WebMessage.Open(alice, topic, WebMessage.Seal(alice, topic, Id, []))!);
    }
}
