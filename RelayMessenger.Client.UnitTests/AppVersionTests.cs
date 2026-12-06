using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class AppVersionTests
{
    [Fact]
    public void Current_IsStampedIntoTheClientAssembly()
    {
        // Test builds are Debug, so the csproj stamps "dev" (Release builds stamp a UTC timestamp).
        Assert.False(string.IsNullOrWhiteSpace(AppVersion.Current));
        Assert.Equal(AppVersion.Current, AppVersion.Read(typeof(AppVersion).Assembly));
    }

    [Fact]
    public void Read_FallsBackToDev_WhenTheAssemblyHasNoStamp()
        => Assert.Equal("dev", AppVersion.Read(typeof(AppVersionTests).Assembly));
}
