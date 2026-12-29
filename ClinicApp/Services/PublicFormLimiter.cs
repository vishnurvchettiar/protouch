using System.Collections.Concurrent;

namespace ClinicApp.Services;

/// <summary>
/// Caps how often public forms can be used. Counts are per phone number or email plus a site-wide total, not per IP:
/// behind the hosting proxy many visitors can share one address. Kept in memory, so a restart clears it.
/// </summary>
public sealed class PublicFormLimiter
{
    public static readonly TimeSpan Window = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, Queue<DateTime>> _uses = new();

    /// <summary>Records one use and returns true, or returns false when <paramref name="key"/> already had <paramref name="limit"/> uses in the last hour.</summary>
    public bool TryUse(string key, int limit, DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        if (_uses.Count > 5000) RemoveIdle(now);
        var uses = _uses.GetOrAdd(key, _ => new Queue<DateTime>());
        lock (uses)
        {
            while (uses.TryPeek(out var oldest) && now - oldest >= Window) uses.Dequeue();
            if (uses.Count >= limit) return false;
            uses.Enqueue(now);
            return true;
        }
    }

    private void RemoveIdle(DateTime now)
    {
        foreach (var (key, uses) in _uses)
            lock (uses)
                if (uses.Count == 0 || now - uses.Last() >= Window) _uses.TryRemove(key, out _);
    }
}
