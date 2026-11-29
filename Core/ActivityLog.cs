using System.Collections.Concurrent;

namespace GhostStage.Core;

internal sealed record ActivityEntry(
    string Time,
    string Engine,
    string Action,
    bool Ok,
    string Detail);

/// <summary>
/// Thread-safe ring buffer of recent background AI actions for live audit visibility.
/// </summary>
internal static class ActivityLog
{
    private const int MaxEntries = 200;
    private static readonly ConcurrentQueue<ActivityEntry> Queue = new();

    public static event Action<ActivityEntry>? EntryAdded;

    public static void Record(string engine, string action, bool ok, string detail)
    {
        var entry = new ActivityEntry(
            DateTime.Now.ToString("HH:mm:ss"),
            engine,
            action,
            ok,
            detail);

        Queue.Enqueue(entry);
        while (Queue.Count > MaxEntries)
            Queue.TryDequeue(out _);

        EntryAdded?.Invoke(entry);
    }

    public static List<ActivityEntry> Snapshot(int limit = 100) =>
        Queue.Reverse().Take(Math.Clamp(limit, 1, MaxEntries)).ToList();
}
