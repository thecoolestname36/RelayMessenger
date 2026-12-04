using Xunit;
using RelayMessenger.Server.Broker;

namespace RelayMessenger.Server.UnitTests;

public sealed class TopicAclTests
{
    [Theory]
    [InlineData("msh/US/2/e/LongFast/!abcd")]
    [InlineData("MSH/US/2/e/LongFast/!abcd")]
    [InlineData("msh/#")]
    public void AllowedTopics(string topic) => Assert.True(TopicAcl.IsAllowedTopic(topic));

    [Theory]
    [InlineData("log/x")]
    [InlineData("$SYS/x")]
    [InlineData("msh")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void DeniedTopics(string? topic) => Assert.False(TopicAcl.IsAllowedTopic(topic));
}
