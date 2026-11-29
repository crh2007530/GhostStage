using System.Collections.Concurrent;

namespace GhostStage.Core;

internal sealed class BackgroundTaskInfo
{
    public string TaskId { get; init; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Engine { get; set; } = "GhostStage";
    public int TotalSteps { get; set; } = 100;
    public int CurrentStep { get; set; }
    public int Percent { get; set; }
    public string StatusText { get; set; } = "准备中...";
    public string State { get; set; } = "running"; // running | done | failed
    public DateTime StartedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Tracks real-time progress bars for one or more concurrent AI background tasks.
/// Displayed live in the non-activating PiP overlay and Control Panel.
/// </summary>
internal static class TaskProgressTracker
{
    private static readonly ConcurrentDictionary<string, BackgroundTaskInfo> Tasks = new();

    public static BackgroundTaskInfo Start(string title, int totalSteps = 100, string engine = "AI", string? taskId = null)
    {
        string id = string.IsNullOrWhiteSpace(taskId) ? $"t_{Guid.NewGuid().ToString("N")[..6]}" : taskId;
        var info = new BackgroundTaskInfo
        {
            TaskId = id,
            Title = title,
            Engine = engine,
            TotalSteps = Math.Max(1, totalSteps),
            CurrentStep = 0,
            Percent = 0,
            StatusText = "启动中...",
            State = "running"
        };
        Tasks[id] = info;
        ActivityLog.Record("Task", "start", true, $"[{id}] {title} ({totalSteps} steps)");
        return info;
    }

    public static BackgroundTaskInfo? Update(string taskId, int? currentStep = null, int? percent = null, string? statusText = null)
    {
        if (!Tasks.TryGetValue(taskId, out var info)) return null;
        if (currentStep.HasValue)
        {
            info.CurrentStep = Math.Max(0, currentStep.Value);
            info.Percent = Math.Clamp((int)Math.Round(info.CurrentStep * 100.0 / info.TotalSteps), 0, 100);
        }
        if (percent.HasValue)
            info.Percent = Math.Clamp(percent.Value, 0, 100);
        if (!string.IsNullOrWhiteSpace(statusText))
            info.StatusText = statusText;
        info.UpdatedAtUtc = DateTime.UtcNow;
        return info;
    }

    public static BackgroundTaskInfo? Finish(string taskId, bool ok = true, string? summary = null)
    {
        if (!Tasks.TryGetValue(taskId, out var info)) return null;
        info.State = ok ? "done" : "failed";
        info.Percent = ok ? 100 : info.Percent;
        info.CurrentStep = ok ? info.TotalSteps : info.CurrentStep;
        info.StatusText = summary ?? (ok ? "已完成" : "执行失败");
        info.UpdatedAtUtc = DateTime.UtcNow;
        ActivityLog.Record("Task", ok ? "done" : "failed", ok, $"[{taskId}] {info.Title}: {info.StatusText}");
        return info;
    }

    public static List<BackgroundTaskInfo> ListActive()
    {
        var cutoff = DateTime.UtcNow.AddSeconds(-12);
        foreach (var kv in Tasks.ToArray())
        {
            if (kv.Value.State != "running" && kv.Value.UpdatedAtUtc < cutoff)
                Tasks.TryRemove(kv.Key, out _);
        }
        return Tasks.Values.OrderByDescending(t => t.State == "running").ThenByDescending(t => t.UpdatedAtUtc).ToList();
    }
}
