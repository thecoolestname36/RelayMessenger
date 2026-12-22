using RelayMessenger.Server.Relay.Broker;

namespace RelayMessenger.Server.Relay.UnitTests;

public sealed class TopicAclTests
{
    [Theory]
    [InlineData("msh/US/2/e/LongFast/!abcd")]
    [InlineData("MSH/US/2/e/LongFast/!abcd")]
    [InlineData("msh/#")]
    public void AllowedTopics(string topic)
    {
        Assert.True(TopicAcl.IsAllowedTopic(topic));
        Assert.True(TopicAcl.IsAllowedPublish(topic));
    }

    [Theory]
    [InlineData("log/x")]
    [InlineData("$SYS/x")]
    [InlineData("relay/req")]
    [InlineData("relay/resp")]
    [InlineData("relay/#")]
    [InlineData("#")]
    [InlineData("msh")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void DeniedTopics_ForSubscribingAndPublishing(string? topic)
    {
        Assert.False(TopicAcl.IsAllowedTopic(topic));
        Assert.False(TopicAcl.IsAllowedPublish(topic));
    }
}
