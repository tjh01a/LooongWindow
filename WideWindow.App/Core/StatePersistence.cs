using System.Text.Json;
using WideWindow.Desktop;
using WideWindow.Windows;

namespace WideWindow.Core;

/// <summary>
/// Persists initial native desktop icon snapshot, virtual wide-layout snapshot,
/// and a crash-detection lock file for 100% safe automatic recovery.
/// </summary>
public static class StatePersistence
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private static string Dir => AppSettings.DataDirectory;
    private static string OriginalBackupPath => Path.Combine(Dir, "original_layout_backup.json");
    private static string VirtualLayoutPath => Path.Combine(Dir, "virtual_layout.json");
    private static string WindowSnapshotPath => Path.Combine(Dir, "window_snapshot.json");
    private static string LockFilePath => Path.Combine(Dir, "running.lock");
    private static readonly object IoLock = new();

    public static int GetRunLockPid()
    {
        try
        {
            if (!File.Exists(LockFilePath)) return 0;
            string txt = File.ReadAllText(LockFilePath);
            int sep = txt.IndexOf('|');
            string first = sep >= 0 ? txt[..sep] : txt;
            return int.TryParse(first.Trim(), out int pid) ? pid : 0;
        }
        catch { return 0; }
    }

    /// <summary>
    /// Write-once permanent backup: NEVER overwrites an existing original_layout_backup.json.
    /// </summary>
    public static void SaveOriginalBackupIfMissing(NativeDesktopSnapshot snapshot)
    {
        try
        {
            if (File.Exists(OriginalBackupPath)) return;
            Directory.CreateDirectory(Dir);
            string tmp = OriginalBackupPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, JsonOptions));
            File.Move(tmp, OriginalBackupPath, overwrite: false);
        }
        catch
        {
            // Never fail startup or touch existing backup
        }
    }

    public static bool HasUncleanShutdownLock() => File.Exists(LockFilePath);

    public static void AcquireRunLock()
    {
        lock (IoLock)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllText(LockFilePath, $"{Environment.ProcessId}|{DateTime.UtcNow:O}");
            }
            catch { }
        }
    }

    public static void ReleaseRunLock()
    {
        lock (IoLock)
        {
            try
            {
                if (File.Exists(LockFilePath)) File.Delete(LockFilePath);
            }
            catch { }
        }
    }

    public static void SaveVirtualLayout(VirtualDesktopLayout layout)
    {
        lock (IoLock)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                string tmp = VirtualLayoutPath + $".{Environment.ProcessId}.tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(layout, JsonOptions));
                File.Move(tmp, VirtualLayoutPath, overwrite: true);
            }
            catch { }
        }
    }

    public static VirtualDesktopLayout? LoadVirtualLayout()
    {
        try
        {
            if (!File.Exists(VirtualLayoutPath)) return null;
            return JsonSerializer.Deserialize<VirtualDesktopLayout>(File.ReadAllText(VirtualLayoutPath), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static void SaveWindowSnapshot(WindowRecoverySnapshot snapshot)
    {
        lock (IoLock)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                string tmp = WindowSnapshotPath + $".{Environment.ProcessId}.tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, JsonOptions));
                File.Move(tmp, WindowSnapshotPath, overwrite: true);
            }
            catch { }
        }
    }

    public static WindowRecoverySnapshot? LoadWindowSnapshot()
    {
        try
        {
            if (!File.Exists(WindowSnapshotPath)) return null;
            return JsonSerializer.Deserialize<WindowRecoverySnapshot>(File.ReadAllText(WindowSnapshotPath), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static void ClearWindowSnapshot()
    {
        lock (IoLock)
        {
            try
            {
                if (File.Exists(WindowSnapshotPath)) File.Delete(WindowSnapshotPath);
            }
            catch { }
        }
    }
}
