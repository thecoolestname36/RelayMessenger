using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace RelayMessenger.Server.Services.UnitTests;

// The one copy of the scan: Common.UnitTests links this file (it can see only Common), this project scans every server assembly.
/// <summary>
/// What an assembly's metadata refers to that opens or makes a message: the web app's channel signer and its keys of a Direct channel, the seal of a message and of a channel's text,
/// Meshtastic's PKI, an AES-CTR, AES-CCM or AES-GCM engine (BouncyCastle's engines and modes, .NET's <c>Aes*</c>). Read from metadata,
/// as <c>TheAssembly_NeverRefersToAPublish</c> (Common.UnitTests) does: a call cannot hide.
/// </summary>
internal static class MessageCipherScan
{
    private static readonly HashSet<string> Names =
    [
        "ChannelSigner", "ChannelSigningKey", "DirectChannelKeys", "DirectChannelKey", "PKIEncryption", "SicBlockCipher", "KCtrBlockCipher", "CcmBlockCipher", "GcmBlockCipher",
        "AesEngine", "AesLightEngine", "AesFastEngine", "Aes", "AesCcm", "AesGcm", "ChaCha20Poly1305",
    ];

    private static readonly string[] Namespaces = ["Org.BouncyCastle.Crypto.Engines", "Org.BouncyCastle.Crypto.Modes"];

    /// <summary>
    /// The one exception: Push's own Web Push encryption (RFC 8291, <c>aes128gcm</c>) uses .NET's <c>AesGcm</c> with an ECDH key and HKDF, in
    /// <c>WebPush</c>. It seals a notification for a browser's endpoint, never a message of a conversation. The identity proof's X25519 is a
    /// key agreement and names no cipher, so nothing else is allowed anywhere.
    /// </summary>
    public static readonly (string Assembly, string Type)[] Allowed = [("RelayMessenger.Server.Services.Push", "System.Security.Cryptography.AesGcm")];

    public static string[] Findings(Assembly assembly, bool withExceptions = true)
    {
        var name = assembly.GetName().Name!;
        using var file = File.OpenRead(assembly.Location);
        using var pe = new PEReader(file);
        var metadata = pe.GetMetadataReader();
        var found = new List<string>();
        foreach (var handle in metadata.TypeReferences)
        {
            var type = metadata.GetTypeReference(handle);
            var ns = metadata.GetString(type.Namespace);
            var simple = metadata.GetString(type.Name);
            if ((Names.Contains(simple) || Namespaces.Contains(ns)) && !(withExceptions && Allowed.Contains((name, $"{ns}.{simple}")))) found.Add($"{ns}.{simple}");
        }
        // A listed type defined inside the assembly (a linked copy of ChannelSigner.cs, say) is no reference: find it by definition.
        foreach (var handle in metadata.TypeDefinitions)
        {
            var type = metadata.GetTypeDefinition(handle);
            var simple = metadata.GetString(type.Name);
            if (Names.Contains(simple)) found.Add($"{metadata.GetString(type.Namespace)}.{simple}");
        }
        foreach (var handle in metadata.MemberReferences)
        {
            var member = metadata.GetMemberReference(handle);
            if (member.Parent.Kind != HandleKind.TypeReference) continue;
            var parent = metadata.GetString(metadata.GetTypeReference((TypeReferenceHandle)member.Parent).Name);
            var called = metadata.GetString(member.Name);
            if (parent == "WebMessage" && called is "Open" or "Seal" or "OpenForChannel" or "SealForChannel") found.Add($"{parent}.{called}");
        }
        return [.. found.Distinct().Order(StringComparer.Ordinal)];
    }
}
