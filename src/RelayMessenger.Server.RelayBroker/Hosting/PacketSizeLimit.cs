using System.Buffers;
using System.IO.Pipelines;
using Microsoft.AspNetCore.Connections;
using MQTTnet.Exceptions;

namespace RelayMessenger.Server.RelayBroker.Hosting;

/// <summary>
/// Ends a connection that is sending an MQTT packet longer than <see cref="MaxPacketLength"/>. MQTTnet has no limit: it
/// gathers a packet whole, up to 256 MB, before anything of ours sees it, and that before the login too.
/// </summary>
public static class PacketSizeLimit
{
    /// <summary>Holds the largest packet we take: a SUBSCRIBE to all Direct channels of an app, each with its member certificate (about 13 KB for 50).</summary>
    public const int MaxPacketLength = 32 * 1024;

    /// <summary>Put before the MQTT handler of an endpoint.</summary>
    public static TBuilder UsePacketSizeLimit<TBuilder>(this TBuilder builder) where TBuilder : IConnectionBuilder
    {
        builder.Use(next => connection =>
        {
            connection.Transport = new LimitedPipe(connection.Transport);
            return next(connection);
        });
        return builder;
    }

    private sealed class LimitedPipe(IDuplexPipe inner) : IDuplexPipe
    {
        public PipeReader Input { get; } = new LimitedReader(inner.Input);
        public PipeWriter Output => inner.Output;
    }

    private sealed class LimitedReader(PipeReader inner) : PipeReader
    {
        private ReadOnlySequence<byte> _buffer;

        public override async ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) => Keep(await inner.ReadAsync(cancellationToken));

        public override bool TryRead(out ReadResult result)
        {
            if (!inner.TryRead(out result)) return false;
            Keep(result);
            return true;
        }

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            // Nothing taken: all of this is the start of one packet that is still coming.
            var unfinished = _buffer.Length > MaxPacketLength && consumed.Equals(_buffer.Start);
            _buffer = default;
            inner.AdvanceTo(consumed, examined);
            if (unfinished) throw new MqttProtocolViolationException($"A packet is longer than {MaxPacketLength} bytes.");
        }

        public override void CancelPendingRead() => inner.CancelPendingRead();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);

        private ReadResult Keep(ReadResult result)
        {
            _buffer = result.Buffer;
            return result;
        }
    }
}
