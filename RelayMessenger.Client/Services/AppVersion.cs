using System.Reflection;

namespace RelayMessenger.Client.Services;

/// <summary>
/// The release this build belongs to: <c>RelayReleaseVersion</c> from the csproj (a UTC
/// <c>yyyyMMddHHmmss</c> timestamp for Release builds, "dev" otherwise). Publish writes the same value into index.html
/// (<c>&lt;meta name="relay-release"&gt;</c>) and names the folder of our own css/js after it (<c>r/{release}/</c>), so it
/// identifies exactly what the browser is running.
/// </summary>
public static class AppVersion
{
    internal const string MetadataKey = "RelayReleaseVersion";

    public static string Current { get; } = Read(typeof(AppVersion).Assembly);

    internal static string Read(Assembly assembly) =>
        assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == MetadataKey)?.Value is { Length: > 0 } v ? v : "dev";
}
