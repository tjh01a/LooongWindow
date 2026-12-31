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
        Directory.CreateDirectory(Dir);
        File.WriteAllText(LockFilePath, $"{Environment.ProcessId}|{DateTime.UtcNow:O}");
    }

    public static void ReleaseRunLock()
    {
        try
        {
            if (File.Exists(LockFilePath))
            {
                File.Delete(LockFilePath);
            }
        }
        catch
        {
            // Ignore
        }
    }

    public static void SaveVirtualLayout(VirtualDesktopLayout layout)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            string tmp = VirtualLayoutPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(layout, JsonOptions));
            File.Move(tmp, VirtualLayoutPath, overwrite: true);
        }
        catch
        {
            // Ignore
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
        try
        {
            Directory.CreateDirectory(Dir);
            string tmp = WindowSnapshotPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, JsonOptions));
            File.Move(tmp, WindowSnapshotPath, overwrite: true);
        }
        catch
        {
            // Ignore transient IO failures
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
        try
        {
            if (File.Exists(WindowSnapshotPath))
            {
                File.Delete(WindowSnapshotPath);
            }
        }
        catch
        {
            // Ignore
        }
    }
}
