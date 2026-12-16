using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RelayMessenger.Push.UnitTests;

public class WebPushTests
{
    private static byte[] B(string base64Url) => Base64Url.DecodeFromChars(base64Url);

    /// <summary>The example of RFC 8291 section 5 with the values of its Appendix A.</summary>
    [Fact]
    public void Encrypt_MatchesTheRfc8291Example()
    {
        var plaintext = B("V2hlbiBJIGdyb3cgdXAsIEkgd2FudCB0byBiZSBhIHdhdGVybWVsb24");
        var asPublic = B("BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8");
        var asPrivate = B("yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw");
        var uaPublic = B("BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4");
        var salt = B("DGv6ra1nlYgDCS1FRnbzlw");
        var auth = B("BTBZMqHH6r4Tts7J_aSIgg");
        const string expected = "DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_" +
                                "yl95bQpu6cVPTpK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN";
        using var sender = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = asPrivate,
            Q = new ECPoint { X = asPublic[1..33], Y = asPublic[33..] },
        });

        Assert.Equal("When I grow up, I want to be a watermelon", Encoding.ASCII.GetString(plaintext));
        Assert.Equal(expected, Base64Url.EncodeToString(WebPush.Encrypt(plaintext, uaPublic, auth, sender, salt)));
    }

    [Fact]
    public void Encrypt_UsesAFreshKeyAndSalt_AndTheSubscriberCanReadIt()
    {
        var browser = new TestBrowser();
        Assert.True(WebPush.TryDecode(browser.P256dh, WebPush.PublicKeyLength, out var key));
        Assert.True(WebPush.TryDecode(browser.Auth, WebPush.AuthLength, out var auth));
        var first = WebPush.Encrypt("hello"u8.ToArray(), key, auth);
        var second = WebPush.Encrypt("hello"u8.ToArray(), key, auth);
        Assert.NotEqual(first[..16], second[..16]);
        Assert.NotEqual(first[21..86], second[21..86]);
        Assert.Equal("hello"u8.ToArray(), browser.Decrypt(first));
    }

    [Fact]
    public void SubscriberKey_MustBeAPointOnTheCurve()
    {
        var good = B(new TestBrowser().P256dh);
        Assert.True(WebPush.IsSubscriberKey(Base64Url.EncodeToString(good)));
        var off = (byte[])good.Clone();
        off[^1] ^= 1;
        Assert.False(WebPush.IsSubscriberKey(Base64Url.EncodeToString(off)));
        var compressed = (byte[])good.Clone();
        compressed[0] = 0x02;
        Assert.False(WebPush.IsSubscriberKey(Base64Url.EncodeToString(compressed)));
        Assert.False(WebPush.IsSubscriberKey(Base64Url.EncodeToString(good[..64])));
        Assert.False(WebPush.IsSubscriberKey("not base64 !"));
        Assert.False(WebPush.IsSubscriberKey(null));
    }

    [Fact]
    public void Vapid_SignsForTheAudience_WithTheKeyItPublishes()
    {
        var privateKey = Vapid.GeneratePrivateKey();
        var vapid = Vapid.Load(privateKey, "mailto:test@example.com")!;
        Assert.Equal(vapid.PublicKey, Vapid.Load(privateKey, "mailto:test@example.com")!.PublicKey);

        var header = vapid.Authorization("https://fcm.googleapis.com");
        Assert.StartsWith("vapid t=", header);
        Assert.EndsWith(", k=" + vapid.PublicKey, header);
        var jwt = header["vapid t=".Length..header.IndexOf(',')].Split('.');
        var point = B(vapid.PublicKey);
        using var key = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = point[1..33], Y = point[33..] } });
        Assert.True(key.VerifyData(Encoding.ASCII.GetBytes(jwt[0] + "." + jwt[1]), B(jwt[2]), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        var claims = JsonDocument.Parse(B(jwt[1])).RootElement;
        Assert.Equal("https://fcm.googleapis.com", claims.GetProperty("aud").GetString());
        Assert.Equal("mailto:test@example.com", claims.GetProperty("sub").GetString());
        var left = DateTimeOffset.FromUnixTimeSeconds(claims.GetProperty("exp").GetInt64()) - DateTimeOffset.UtcNow;
        Assert.InRange(left.TotalHours, 0, 24);
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // zero
    [InlineData("__________________________________________8")] // not below the curve order
    public void Vapid_RefusesWhatIsNotAPrivateKey(string privateKey) => Assert.Null(Vapid.Load(privateKey, "mailto:test@example.com"));

    [Fact]
    public void Topic_IsShort_AndPerChannel()
    {
        var topic = PushSender.Topic("text", "MediumFast");
        Assert.InRange(topic.Length, 1, 32);
        Assert.True(Base64Url.IsValid(topic));
        Assert.NotEqual(topic, PushSender.Topic("text", "Hiking"));
    }
}
