using System.Diagnostics;
using WideWindow.Core;
using WideWindow.Desktop;
using WideWindow.Interop;
using WideWindow.Windows;

namespace WideWindow.Core;

/// <summary>
/// Zero-CPU companion watchdog process (`--watchdog <pid>`).
/// Uses a named kernel EventWaitHandle so clean exits finish in <1ms with zero leftover temp files;
/// if killed via Task Manager / taskkill / crash, immediately restores DefView & off-screen windows.
/// </summary>
public static class Watchdog
{
    private static EventWaitHandle? _stopEvent;

    private static string StopEventName(int mainPid) => $@"Local\LooongWindow_WatchdogStop_{mainPid}";

    public static Process? SpawnForCurrentProcess()
    {
        try
        {
            _stopEvent?.Dispose();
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
        try
        {
            _stopEvent?.Set();
        }
        catch
        {
            // Ignore
        }

        try
        {
            if (watchdogProcess != null && !watchdogProcess.HasExited)
            {
                if (!watchdogProcess.WaitForExit(150))
                {
                    watchdogProcess.Kill();
                }
            }
        }
        catch
        {
            // Ignore
        }
        finally
        {
            _stopEvent?.Dispose();
            _stopEvent = null;
        }
    }

    public static void Run(int mainPid)
    {
        bool cleanExit = false;
        try
        {
            using var stopEvt = EventWaitHandle.OpenExisting(StopEventName(mainPid));
            using var main = Process.GetProcessById(mainPid);
            using var mainHandle = new ManualResetEvent(false)
            {
                SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(main.Handle, ownsHandle: false)
            };

            int signaled = WaitHandle.WaitAny([stopEvt, mainHandle]);
            cleanExit = signaled == 0 || stopEvt.WaitOne(0);
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            // Main process already signaled clean exit or closed handle
            return;
        }
        catch
        {
            // Fallback: wait on process exit if handle access failed
            try
            {
                using var main = Process.GetProcessById(mainPid);
                main.WaitForExit();
            }
            catch { }
        }

        if (cleanExit) return;

        // Unclean termination! Immediately restore native desktop visibility, opacity,
        // AND pull every off-screen Mode B window back onto the primary monitor work area.
        var handles = DesktopWindowFinder.FindDesktop();
        if (handles != null)
        {
            Win32.SetLayeredWindowAttributes(handles.DefView, 0, 255, Win32.LWA_ALPHA);
            Win32.ShowWindow(handles.ListView, Win32.SW_SHOWNA);
            Win32.ShowWindow(handles.DefView, Win32.SW_SHOWNA);
            Win32.RedrawWindow(handles.DefView, IntPtr.Zero, IntPtr.Zero,
                Win32.RDW_INVALIDATE | Win32.RDW_ERASE | Win32.RDW_ALLCHILDREN | Win32.RDW_UPDATENOW);
        }

        try
        {
            WindowManagerDriver.RecoverWindowsFromCrashSnapshot();
        }
        catch
        {
            // Best-effort crash recovery
        }
    }
}
