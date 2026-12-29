using System.Threading.Channels;

namespace RelayMessenger.Server.Services.Push.Services;

/// <summary>The alerts waiting to be sent; when it is full the oldest is dropped.</summary>
public sealed class PushQueue
{
    private readonly Channel<PushJob> _channel = Channel.CreateBounded<PushJob>(new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest });

    public ChannelWriter<PushJob> Writer => _channel.Writer;
    public ChannelReader<PushJob> Reader => _channel.Reader;
}
