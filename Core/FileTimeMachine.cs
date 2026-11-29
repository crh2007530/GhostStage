using System.Text.Json;

namespace GhostStage.Core;

internal sealed record BackupRecord(
    string BackupId,
    string OriginalPath,
    string BackupPath,
    DateTime CreatedAtUtc,
    long SizeBytes);

/// <summary>
/// Lightweight local "Time Machine" for files modified by AI via WPS / SolidWorks COM engines.
/// Automatically snapshots the original file before any write so users can undo in 1 click.
/// </summary>
internal static class FileTimeMachine
{
    private static readonly string BackupDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GhostStage",
        "Backups");

    private static readonly string IndexPath = Path.Combine(BackupDir, "index.json");
    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static BackupRecord? BackupBeforeModify(string? originalPath)
    {
        if (string.IsNullOrWhiteSpace(originalPath) || !File.Exists(originalPath))
            return null;

        lock (Sync)
        {
            Directory.CreateDirectory(BackupDir);
            string id = $"{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid().ToString("N")[..6]}";
            string fileName = Path.GetFileName(originalPath);
            string destPath = Path.Combine(BackupDir, $"{id}_{fileName}");
            File.Copy(originalPath, destPath, overwrite: true);

            var info = new FileInfo(destPath);
            var rec = new BackupRecord(id, Path.GetFullPath(originalPath), destPath, DateTime.UtcNow, info.Length);

            var list = LoadIndexUnlocked();
            list.Add(rec);
            // Keep latest 50 backups
            while (list.Count > 50)
            {
                var oldest = list[0];
                list.RemoveAt(0);
                try { if (File.Exists(oldest.BackupPath)) File.Delete(oldest.BackupPath); } catch { }
            }
            SaveIndexUnlocked(list);
            return rec;
        }
    }

    public static List<BackupRecord> ListBackups()
    {
        lock (Sync)
        {
            return LoadIndexUnlocked().OrderByDescending(x => x.CreatedAtUtc).ToList();
        }
    }

    public static (bool ok, string message, string? restoredPath) Restore(string? backupId = null)
    {
        lock (Sync)
        {
            var list = LoadIndexUnlocked();
            if (list.Count == 0)
                return (false, "No backups available.", null);

            var target = string.IsNullOrWhiteSpace(backupId)
                ? list.OrderByDescending(x => x.CreatedAtUtc).First()
                : list.FirstOrDefault(x => x.BackupId == backupId);

            if (target is null)
                return (false, $"Backup '{backupId}' not found.", null);

            if (!File.Exists(target.BackupPath))
                return (false, "Backup file is missing on disk.", null);

            File.Copy(target.BackupPath, target.OriginalPath, overwrite: true);
            return (true, $"Restored '{Path.GetFileName(target.OriginalPath)}' from backup {target.BackupId}.", target.OriginalPath);
        }
    }

    private static List<BackupRecord> LoadIndexUnlocked()
    {
        try
        {
            if (!File.Exists(IndexPath)) return [];
            return JsonSerializer.Deserialize<List<BackupRecord>>(File.ReadAllText(IndexPath)) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static void SaveIndexUnlocked(List<BackupRecord> list)
    {
        File.WriteAllText(IndexPath, JsonSerializer.Serialize(list, Opts));
    }
}
