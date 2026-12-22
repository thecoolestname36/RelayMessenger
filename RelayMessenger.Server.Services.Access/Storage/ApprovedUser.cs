using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Access.Services;

namespace RelayMessenger.Server.Services.Access.Storage;

/// <summary>An identity an admin approved: its key (canonical base64), the name it gave, which admin (node <c>!xxxxxxxx</c>) approved it and when (Unix ms). Its node is the key's.</summary>
internal sealed record ApprovedUser(string Key, string Label, string By, long AtMs)
{
    /// <summary>The key's node, derived once.</summary>
    public uint Node { get; } = IdentityKeys.NodeOf(Key);
}
