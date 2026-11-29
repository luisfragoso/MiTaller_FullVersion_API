using System.Threading.Channels;

namespace MiTaller.Services.Push
{
    public record PushMessage(Guid UserId, string Title, string Body, Dictionary<string, string> Data);

    /// <summary>In-memory hand-off so saving a notification never waits on Firebase.</summary>
    public class PushQueue
    {
        private readonly Channel<PushMessage> _channel =
            Channel.CreateBounded<PushMessage>(new BoundedChannelOptions(5000) { FullMode = BoundedChannelFullMode.DropOldest });

        public void Enqueue(PushMessage message) => _channel.Writer.TryWrite(message);

        public IAsyncEnumerable<PushMessage> ReadAllAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);
    }
}
