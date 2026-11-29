using GhostStage.Native;

namespace GhostStage.Core;

internal sealed class StagedWindow
{
    public IntPtr Hwnd { get; init; }
    public string Title { get; set; } = string.Empty;
    public string ProcessName { get; init; } = string.Empty;
    public uint ProcessId { get; init; }
    public Win32.RECT OriginalRect { get; init; }
    public IntPtr OriginalExStyle { get; init; }
    public Point StagedPosition { get; set; }
    public DateTime StagedAtUtc { get; init; } = DateTime.UtcNow;
    public int BlockedFocusSteals { get; set; }
    public int PreventedMinimizes { get; set; }
}

internal sealed record WindowSummary(
    long Hwnd,
    string Title,
    string ProcessName,
    uint ProcessId,
    bool IsStaged,
    bool IsMinimized,
    int X,
    int Y,
    int Width,
    int Height);
