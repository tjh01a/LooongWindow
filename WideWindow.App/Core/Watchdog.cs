using System.Diagnostics;
using WideWindow.Desktop;
using WideWindow.Interop;
using WideWindow.Windows;

namespace WideWindow.Core;

/// <summary>
/// Zero-CPU companion watchdog process (`--watchdog &lt;pid&gt;`).
/// - Holds its own handle to the named stop event so parent death can never destroy the kernel object before we open it.
/// - Clean exit is strictly determined by the signaled stop event (never by "process handle already gone").
/// - Crash recovery never touches DefView or windows if a newer live LooongWindow instance already owns running.lock.
/// </summary>
public static class Watchdog
{
    private static EventWaitHandle? _stopEvent;

    private static string StopEventName(int mainPid) => $@"Local\LooongWindow_WatchdogStop_{mainPid}";

    public static Process? SpawnForCurrentProcess()
    {
        try
        {
            try { _stopEvent?.Dispose(); } catch { }
            _stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, StopEventName(Environment.ProcessId));
            _stopEvent.Reset();

            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return null;

            return Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"--watchdog {Environment.ProcessId}",
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }
        catch
        {
            return null;
        }
    }

    public static void SignalCleanExitAndStop(Process? watchdogProcess)
    {
        try { _stopEvent?.Set(); } catch { }

        try
        {
            if (watchdogProcess != null && !watchdogProcess.HasExited)
            {
                // Give watchdog ample time to observe clean signal and exit on its own; never force-kill prematurely.
                watchdogProcess.WaitForExit(2500);
            }
        }
        catch { }
        finally
        {
            try { watchdogProcess?.Dispose(); } catch { }
            try { _stopEvent?.Dispose(); } catch { }
            _stopEvent = null;
        }
    }

    public static void Run(int mainPid)
    {
        bool cleanExit = false;
        Process? main = null;

        try
        {
            // Constructor opens existing event OR creates a new one and keeps the kernel object alive in THIS process.
            using var stopEvt = new EventWaitHandle(false, EventResetMode.ManualReset, StopEventName(mainPid), out bool createdNew);

            try { main = Process.GetProcessById(mainPid); }
            catch (ArgumentException) { main = null; } // Already exited before we could open a handle
            catch (InvalidOperationException) { main = null; }
            catch (System.ComponentModel.Win32Exception) { main = null; }

            if (main == null)
            {
                cleanExit = !createdNew && stopEvt.WaitOne(0);
            }
            else
            {
                using (main)
                {
                    try
                    {
                        // Clean exit is signaled via stopEvt (immediate wake). Crash exit detected via HasExited within <=250ms.
                        while (!stopEvt.WaitOne(250))
                        {
                            if (main.HasExited) break;
                        }
                        cleanExit = stopEvt.WaitOne(0);
                    }
                    catch
                    {
                        cleanExit = stopEvt.WaitOne(0);
                    }
                }
            }

            if (cleanExit) return;
        }
        catch
        {
            // On unexpected exception, check the clean-exit event one last time before touching anything.
            try
            {
                using var evt = new EventWaitHandle(false, EventResetMode.ManualReset, StopEventName(mainPid));
                if (evt.WaitOne(0)) return;
            }
            catch { }
        }

        // Unclean termination confirmed. Abort if a different live instance already owns the run lock.
        if (IsAnotherLiveInstanceOwningLock(mainPid)) return;

        try
        {
            var handles = DesktopWindowFinder.FindDesktop();
            if (handles != null)
            {
                Win32.SetLayeredWindowAttributes(handles.DefView, 0, 255, Win32.LWA_ALPHA);
                Win32.ShowWindow(handles.ListView, Win32.SW_SHOWNA);
                Win32.ShowWindow(handles.DefView, Win32.SW_SHOWNA);
                Win32.RedrawWindow(handles.DefView, IntPtr.Zero, IntPtr.Zero,
                    Win32.RDW_INVALIDATE | Win32.RDW_ERASE | Win32.RDW_ALLCHILDREN | Win32.RDW_UPDATENOW);
            }
        }
        catch { }

        try
        {
            WindowManagerDriver.RecoverWindowsFromCrashSnapshot();
        }
        catch { }

        // Only release lock if it still belongs to the dead mainPid (never delete a newer instance's lock).
        try
        {
            if (StatePersistence.GetRunLockPid() == mainPid) StatePersistence.ReleaseRunLock();
        }
        catch { }
    }

    private static bool IsAnotherLiveInstanceOwningLock(int deadMainPid)
    {
        try
        {
            int lockPid = StatePersistence.GetRunLockPid();
            if (lockPid <= 0 || lockPid == deadMainPid) return false;
            using var p = Process.GetProcessById(lockPid);
            return !p.HasExited && string.Equals(p.ProcessName, "LooongWindow", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}
