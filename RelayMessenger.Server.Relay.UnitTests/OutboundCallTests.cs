using System.Reflection;
using System.Reflection.Emit;

namespace RelayMessenger.Server.Relay.UnitTests;

/// <summary>
/// The relay depends on Relay Services for one narrow question and on nobody else (docs/approvals-contract.md §5). Read from what the
/// compiled code refers to, so a call cannot hide.
/// </summary>
public class OutboundCallTests
{
    private const string Asks = "RelayMessenger.Server.Relay.Approval";

    [Fact]
    public void TheRelay_CallsAnotherServerOnlyToAsk()
    {
        var callers = typeof(Program).Assembly.GetTypes().Where(t => References(t).Any(CallsOut)).ToArray();

        Assert.Contains(callers, t => t.Namespace == Asks); // the control: the scan sees the one that is there
        Assert.All(callers, t => Assert.Equal(Asks, t.Namespace));
        Assert.Contains(typeof(Program).Assembly.GetTypes(), t => t.Namespace != Asks && References(t).Any()); // and it reads the others
    }

    /// <summary>What opens a connection to somewhere else: HTTP, sockets, mail, name lookups, an MQTT client.</summary>
    private static bool CallsOut(Type type)
        => type.Namespace is { } ns && (ns == "System.Net.Http" || ns.StartsWith("System.Net.Http.", StringComparison.Ordinal) || ns == "Microsoft.Extensions.Http" ||
               ns.StartsWith("System.Net.Sockets", StringComparison.Ordinal) || ns.StartsWith("System.Net.Mail", StringComparison.Ordinal) || ns.StartsWith("System.Net.Quic", StringComparison.Ordinal))
           || type.FullName is "System.Net.WebSockets.ClientWebSocket" or "System.Net.WebClient" or "System.Net.WebRequest" or "System.Net.HttpWebRequest" or "System.Net.Dns"
               or "Microsoft.Extensions.DependencyInjection.HttpClientFactoryServiceCollectionExtensions" or "MQTTnet.IMqttClient" or "MQTTnet.MqttClient" or "MQTTnet.MqttClientFactory";

    /// <summary>Every type that a type's fields, signatures and method bodies name. Closures and state machines are types of their own, in the same namespace.</summary>
    private static IEnumerable<Type> References(Type type)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        var found = new HashSet<Type>();
        void Add(Type? t)
        {
            if (t is null || !found.Add(t)) return;
            if (t.HasElementType) Add(t.GetElementType());
            foreach (var argument in t.GetGenericArguments()) Add(argument);
        }
        void AddMember(MemberInfo? member)
        {
            Add(member as Type ?? member?.DeclaringType);
            if (member is FieldInfo field) Add(field.FieldType);
            if (member is MethodInfo method) { Add(method.ReturnType); foreach (var argument in method.GetGenericArguments()) Add(argument); }
            if (member is MethodBase called) foreach (var parameter in called.GetParameters()) Add(parameter.ParameterType);
        }

        foreach (var field in type.GetFields(all)) AddMember(field);
        foreach (var method in type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all)))
        {
            AddMember(method);
            if (method.GetMethodBody() is not { } body) continue;
            foreach (var local in body.LocalVariables) Add(local.LocalType);
            foreach (var token in Tokens(body.GetILAsByteArray()!))
                AddMember(type.Module.ResolveMember(token, type.IsGenericType ? type.GetGenericArguments() : null, method.IsGenericMethod ? method.GetGenericArguments() : null));
        }
        return found;
    }

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!).ToDictionary(o => o.Value);

    /// <summary>The metadata tokens of the types, fields and methods a method body names.</summary>
    private static IEnumerable<int> Tokens(byte[] il)
    {
        for (var at = 0; at < il.Length;)
        {
            var op = OpCodesByValue[il[at] == 0xFE ? (short)((il[at] << 8) | il[at + 1]) : il[at]];
            at += op.Size;
            if (op.OperandType is OperandType.InlineField or OperandType.InlineMethod or OperandType.InlineTok or OperandType.InlineType) yield return BitConverter.ToInt32(il, at);
            at += op.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, at),
                _ => 4,
            };
        }
    }
}
