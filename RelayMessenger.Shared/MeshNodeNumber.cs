namespace RelayMessenger.Shared;

/// <summary>
/// The node number that belongs to a public key, as Meshtastic firmware 2.8 derives it: <c>my_node_num =
/// crc32(public_key)</c> (CRC-32 IEEE, the zlib one). The web client takes its node number from its key the same way, so
/// restoring a saved private key restores the node number too, and the relay derives a session's node from the key it
/// proved instead of trusting a claim.
/// </summary>
public static class MeshNodeNumber
{
    /// <summary>The broadcast address; never a node.</summary>
    public const uint Broadcast = 0xFFFFFFFF;

    private static readonly uint[] Table = BuildTable();

    /// <summary>The node number for this public key.</summary>
    public static uint FromPublicKey(ReadOnlySpan<byte> publicKey) => Crc32(publicKey);

    /// <summary>False for the numbers no node may have (0 to 3 are reserved, and the broadcast address).</summary>
    public static bool IsUsable(uint node) => node > 3 && node != Broadcast;

    /// <summary>CRC-32 IEEE 802.3 (reflected 0xEDB88320, initial value and final XOR 0xFFFFFFFF), as the firmware's <c>crc32Buffer</c>.</summary>
    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data) crc = (crc >> 8) ^ Table[(crc ^ b) & 0xFF];
        return ~crc;
    }

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (var i = 0u; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1;
            table[i] = c;
        }
        return table;
    }
}
