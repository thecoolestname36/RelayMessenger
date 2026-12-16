using System.Net.Http.Json;
using System.Security.Cryptography;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.UnitTests;

/// <summary>
/// The PSK proof of a subscribe (worker B ports the identity-challenge half): a proof holds only for the key's channel
/// name, the fresh challenge and the identity key of the token, and it is matched against the stored keys of that name.
/// </summary>
public sealed class ProofTests : IAsyncLifetime
{
    private readonly TestBrowser _anna = new("https://fcm.googleapis.com/fcm/send/anna");
    private readonly TestBrowser _mallory = new("https://fcm.googleapis.com/fcm/send/mallory");
    private PushHost _host = null!;

    public async Task InitializeAsync()
    {
        _host = await PushHost.StartAsync();
        await _host.EnableAsync(_anna, TestChannel.Hiking);
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private async Task<PushChannelState> Check(TestBrowser tokenOf, PushChannelEntry entry, ChallengeResponse c)
    {
        var response = await _host.As(tokenOf).PostAsJsonAsync(ServicesRoutes.PushCheck, new PushCheckBody(c.Id, [entry]), ServicesJson.Options);
        Assert.True(response.IsSuccessStatusCode);
        return Assert.Single((await response.Content.ReadFromJsonAsync<PushStatesResponse>(ServicesJson.Options))!.Channels);
    }

    [Fact]
    public async Task AProof_MatchesTheStoredKeyOfTheChannel()
    {
        var c = _host.NewChallenge();
        var state = await Check(_anna, _host.Entry(c, _anna, TestChannel.Hiking), c);
        Assert.Equal(TestChannel.Hiking.IdText, state.Conversation);
    }

    /// <summary>A seen subscribe cannot be replayed under another identity key.</summary>
    [Fact]
    public async Task AProof_IsBoundToTheIdentityKey()
    {
        var c = _host.NewChallenge();
        var stolen = _host.Entry(c, _anna, TestChannel.Hiking);
        Assert.Null((await Check(_mallory, stolen, c)).Conversation);
    }

    [Fact]
    public async Task AProof_IsBoundToTheChallenge_AndTheName()
    {
        var c = _host.NewChallenge();
        var other = _host.NewChallenge();
        Assert.Null((await Check(_anna, _host.Entry(other, _anna, TestChannel.Hiking), c)).Conversation); // proof of another challenge
        Assert.Null((await Check(_anna, _host.Entry(c, _anna, "Hiking2", TestChannel.Hiking.Expanded), c)).Conversation); // no such channel
        // The proof of one name does not pass for another name that holds a different key.
        await _host.EnableAsync(_anna, TestChannel.MediumFast);
        var forMedium = _host.Entry(c, _anna, TestChannel.MediumFast);
        Assert.Null((await Check(_anna, forMedium with { Name = "Hiking" }, c)).Conversation);
    }

    [Fact]
    public async Task AWrongPsk_LooksLikeAnUnknownChannel()
    {
        var c = _host.NewChallenge();
        var wrong = _host.Entry(c, _anna, "Hiking", RandomNumberGenerator.GetBytes(32));
        Assert.Equal(new PushChannelState("Hiking", null, false, false), await Check(_anna, wrong, c));
    }

    [Fact]
    public void KeylessKeys_ProveNothing()
    {
        var proof = ChannelKeyProof.Compute([], new byte[64], new byte[32], "Open");
        Assert.False(ChannelKeyProof.Verify([], new byte[64], new byte[32], "Open", proof));
    }
}
