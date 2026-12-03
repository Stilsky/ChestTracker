using System.Collections.Concurrent;
using System.Threading.Channels;

namespace ChestCounter;

/// <summary>
/// Thread-safe Server-Sent Events (SSE) broadcaster for pushing live stats and overlay updates
/// to both the dashboard and the transparent /overlay page.
/// </summary>
public sealed class SseHub
{
    private readonly ConcurrentDictionary<Guid, Channel<(string EventName, string Json)>> _clients = new();

    public (Guid Id, ChannelReader<(string EventName, string Json)> Reader) Subscribe()
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<(string, string)>(new BoundedChannelOptions(16)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        _clients[id] = channel;
        return (id, channel.Reader);
    }

    public void Unsubscribe(Guid id)
    {
        if (_clients.TryRemove(id, out var ch))
        {
            ch.Writer.TryComplete();
        }
    }

    public void Broadcast(string eventName, string jsonPayload)
    {
        foreach (var (_, ch) in _clients)
        {
            ch.Writer.TryWrite((eventName, jsonPayload));
        }
    }

    public int ClientCount => _clients.Count;
}
