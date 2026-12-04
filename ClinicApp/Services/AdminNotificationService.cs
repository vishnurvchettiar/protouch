using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace ClinicApp.Services;

public sealed record AdminNotification(string Type, string Title, string Message, DateTime CreatedAtUtc);

/// <summary>In-process fan-out for live admin notifications. Each connected admin gets its own stream.</summary>
public sealed class AdminNotificationService
{
    private readonly ConcurrentDictionary<Guid, Channel<AdminNotification>> _subscribers = new();

    public async IAsyncEnumerable<AdminNotification> Subscribe([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateUnbounded<AdminNotification>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        _subscribers[id] = channel;
        try
        {
            await foreach (var notification in channel.Reader.ReadAllAsync(cancellationToken))
                yield return notification;
        }
        finally
        {
            _subscribers.TryRemove(id, out _);
            channel.Writer.TryComplete();
        }
    }

    public ValueTask PublishAsync(AdminNotification notification)
    {
        foreach (var channel in _subscribers.Values)
            channel.Writer.TryWrite(notification);
        return ValueTask.CompletedTask;
    }
}
