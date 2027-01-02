using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using WideWindow.Diagnostics;
using Win32 = WideWindow.Interop.Win32;

namespace WideWindow.Shell;

public sealed class DesktopShellItem
{
    public string Key { get; set; } = string.Empty;          // Canonical parsing name (or display fallback)
    public string DisplayName { get; set; } = string.Empty;   // Desktop label (matches SysListView32 text)
    public string EditingName { get; set; } = string.Empty;   // For F2 inline rename
    public string ParsingName { get; set; } = string.Empty;
    public string? FullPath { get; set; }
    public bool IsFolder { get; init; }
    public bool IsRecycleBin { get; init; }
    public byte[] PidlBytes { get; set; } = [];
}

public readonly record struct FolderViewDesktopIcon(
    DesktopShellItem ShellItem,
    int X,
    int Y);

/// <summary>
/// Pure Win32 Shell COM integration for Route A:
/// - Enumerates all Desktop items (User Desktop + Public Desktop + virtual items like Recycle Bin / This PC).
/// - Displays 100% native Windows context menus (IContextMenu3 + HandleMenuMsg2) for both items and desktop background.
/// - Handles native double-click open (ShellExecuteEx PIDL), F2 rename (IShellFolder::SetNameOf),
///   Delete to Recycle Bin (SHFileOperation FOF_ALLOWUNDO), Cut/Copy/Paste, and native OLE drag-out (SHDoDragDrop)
///   into WeChat, browsers, Explorer, and any third-party app.
/// - Renders high-DPI native IShellItemImageFactory + Segoe UI drop-shadow fallback sprites for newly created/renamed files.
/// </summary>
public static class DesktopShellService
{
    private const uint SHCONTF_FOLDERS = 0x00020;
    private const uint SHCONTF_NONFOLDERS = 0x00040;
    private const uint SHGDN_NORMAL = 0x0000;
    private const uint SHGDN_INFOLDER = 0x0001;
    private const uint SHGDN_FOREDITING = 0x1000;
    private const uint SHGDN_FORPARSING = 0x8000;
    private const uint SFGAO_FOLDER = 0x20000000;
    private const uint SFGAO_STREAM = 0x00400000;

    private const uint CMF_NORMAL = 0x00000000;
    private const uint CMF_EXPLORE = 0x00000004;
    private const uint CMF_CANRENAME = 0x00000010;
    private const uint CMF_EXTENDEDVERBS = 0x00000100;

    private const uint GCS_VERBW = 0x00000004;
    private const uint CMIC_MASK_UNICODE = 0x00004000;
    private const uint CMIC_MASK_PTINVOKE = 0x20000000;

    private const uint TPM_LEFTALIGN = 0x0000;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_RETURNCMD = 0x0100;

    private const uint SEE_MASK_IDLIST = 0x00000004;
    private const int SW_SHOWNORMAL = 1;

    private const uint DROPEFFECT_COPY = 1;
    private const uint DROPEFFECT_MOVE = 2;
    private const uint DROPEFFECT_LINK = 4;

    private const uint FO_MOVE = 0x0001;
    private const uint FO_COPY = 0x0002;
    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOCONFIRMATION = 0x0010;

    private const int WM_INITMENUPOPUP = 0x0117;
    private const int WM_DRAWITEM = 0x002B;
    private const int WM_MEASUREITEM = 0x002C;
    private const int WM_MENUCHAR = 0x0120;

    private static readonly Guid IID_IContextMenu = new("000214E4-0000-0000-C000-000000000046");
    private static readonly Guid IID_IContextMenu2 = new("000214F4-0000-0000-C000-000000000046");
    private static readonly Guid IID_IContextMenu3 = new("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719");
    private static readonly Guid IID_IDataObject = new("0000010E-0000-0000-C000-000000000046");
    private static readonly Guid IID_IShellItemImageFactory = new("BCC18B79-BA16-442F-80C4-8A59C30C463B");
    private static readonly Guid CLSID_ShellWindows = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private static readonly Guid IID_IServiceProvider = new("6D5140C1-7436-11CE-8034-00AA006009FA");
    private static readonly Guid SID_STopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
    private static readonly Guid IID_IShellBrowser = new("000214E2-0000-0000-C000-000000000046");
    private static readonly Guid IID_IFolderView = new("CDE725B0-CCC9-4519-917E-325D72FAB4CE");
    private static readonly Guid IID_IShellFolder = new("000214E6-0000-0000-C000-000000000046");
    private const int SWC_DESKTOP = 8;
    private const int SWFO_NEEDDISPATCH = 1;
    private const int SVGIO_ALLVIEW = 2;

    /// <summary>
    /// Zero-injection official Shell COM reader:
    /// IShellWindows(SWC_DESKTOP) via safe IDispatch -> IServiceProvider -> IShellBrowser -> IFolderView::ItemCount / Item / GetItemPosition.
    /// Avoids OpenProcess / VirtualAllocEx / ReadProcessMemory into explorer.exe completely (AV & anti-cheat safe!).
    /// </summary>
    public static List<FolderViewDesktopIcon>? ReadDesktopIconsViaFolderView()
    {
        object? swObj = null;
        object? dispObj = null;
        IntPtr pBrowser = IntPtr.Zero;
        IntPtr pView = IntPtr.Zero;
        IShellBrowser? sb = null;
        IFolderView? fv = null;
        IShellFolder? desktopFolder = null;

        try
        {
            var swType = Type.GetTypeFromCLSID(CLSID_ShellWindows);
            if (swType == null) return null;
            swObj = Activator.CreateInstance(swType);
            if (swObj == null) return null;

            // Use IDispatch late-binding with VT_EMPTY (null) for pvarLocRoot -> 100% immune to vtable/VARIANT mismatch!
            object?[] args = [0 /* CSIDL_DESKTOP */, null, SWC_DESKTOP, 0, SWFO_NEEDDISPATCH];
            var pm = new System.Reflection.ParameterModifier(5);
            pm[0] = true;
            pm[1] = true;
            pm[3] = true;
            dispObj = swType.InvokeMember(
                "FindWindowSW",
                System.Reflection.BindingFlags.InvokeMethod,
                null,
                swObj,
                args,
                [pm],
                null,
                null);

            if (dispObj is not IComServiceProvider sp) return null;

            Guid sid = SID_STopLevelBrowser;
            Guid iidSb = IID_IShellBrowser;
            if (sp.QueryService(ref sid, ref iidSb, out pBrowser) != 0 || pBrowser == IntPtr.Zero)
                return null;

            sb = (IShellBrowser)Marshal.GetObjectForIUnknown(pBrowser);
            if (sb.QueryActiveShellView(out pView) != 0 || pView == IntPtr.Zero)
                return null;

            if (Marshal.GetObjectForIUnknown(pView) is not IFolderView folderView) return null;
            fv = folderView;
            if (fv is IFolderView2 fv2 && fv2.GetViewModeAndIconSize(out _, out int iconSzPx) == 0 && iconSzPx >= 16 && iconSzPx <= 256)
            {
                LastQueriedDesktopIconSizePx = iconSzPx;
            }

            if (SHGetDesktopFolder(out desktopFolder) != 0 || desktopFolder == null)
                return null;

            if (fv.ItemCount(SVGIO_ALLVIEW, out int count) != 0 || count < 0) return null;
            var results = new List<FolderViewDesktopIcon>(Math.Max(16, count));

            for (int i = 0; i < count; i++)
            {
                if (fv.Item(i, out IntPtr pidl) != 0 || pidl == IntPtr.Zero) continue;
                try
                {
                    if (fv.GetItemPosition(pidl, out POINT pos) != 0) continue;

                    string displayName = GetDisplayName(desktopFolder, pidl, SHGDN_NORMAL);
                    string editingName = GetDisplayName(desktopFolder, pidl, SHGDN_INFOLDER | SHGDN_FOREDITING);
                    string parsingName = GetDisplayName(desktopFolder, pidl, SHGDN_FORPARSING);
                    if (string.IsNullOrEmpty(displayName)) displayName = Path.GetFileName(parsingName);
                    if (string.IsNullOrEmpty(editingName)) editingName = displayName;

                    uint attrs = SFGAO_FOLDER | SFGAO_STREAM;
                    IntPtr[] arr = [pidl];
                    desktopFolder.GetAttributesOf(1, arr, ref attrs);
                    bool isFolder = (attrs & SFGAO_FOLDER) != 0 && (attrs & SFGAO_STREAM) == 0;
                    bool isRecycleBin = parsingName.Contains("645FF040-5081-101B-9F08-00AA002F954E", StringComparison.OrdinalIgnoreCase);

                    string? fullPath = null;
                    if (!string.IsNullOrEmpty(parsingName) &&
                        !parsingName.StartsWith("::", StringComparison.Ordinal) &&
                        (File.Exists(parsingName) || Directory.Exists(parsingName)))
                    {
                        fullPath = parsingName;
                    }

                    byte[] pidlBytes = CopyPidlToBytes(pidl);
                    if (pidlBytes.Length == 0) continue;

                    string key = BuildStableKey(fullPath, parsingName, pidlBytes);
                    var item = new DesktopShellItem
                    {
                        Key = key,
                        DisplayName = displayName,
                        EditingName = editingName,
                        ParsingName = parsingName,
                        FullPath = fullPath,
                        IsFolder = isFolder,
                        IsRecycleBin = isRecycleBin,
                        PidlBytes = pidlBytes
                    };
                    results.Add(new FolderViewDesktopIcon(item, pos.X, pos.Y));
                }
                finally
                {
                    Marshal.FreeCoTaskMem(pidl);
                }
            }

            DebugLogger.Log("Shell", $"Read {results.Count} desktop icon positions via official IFolderView COM (0 OpenProcess/injection!).");
            return results;
        }
        catch (Exception ex)
        {
            DebugLogger.Log("Shell", $"IFolderView COM reader unavailable ({ex.Message}); native desktop will remain visible (zero cross-process memory access).");
            return null;
        }
        finally
        {
            // Marshal.GetObjectForIUnknown AddRefs the interface; we still own and must Release the raw out pointers.
            if (fv != null) try { Marshal.ReleaseComObject(fv); } catch { }
            if (pView != IntPtr.Zero) try { Marshal.Release(pView); } catch { }
            if (sb != null) try { Marshal.ReleaseComObject(sb); } catch { }
            if (pBrowser != IntPtr.Zero) try { Marshal.Release(pBrowser); } catch { }
            if (desktopFolder != null) try { Marshal.ReleaseComObject(desktopFolder); } catch { }
            if (dispObj != null && Marshal.IsComObject(dispObj)) try { Marshal.ReleaseComObject(dispObj); } catch { }
            if (swObj != null && Marshal.IsComObject(swObj)) try { Marshal.ReleaseComObject(swObj); } catch { }
        }
    }

    public static List<DesktopShellItem> EnumerateDesktopItems() => TryEnumerateDesktopItems() ?? new List<DesktopShellItem>();

    public static List<DesktopShellItem>? TryEnumerateDesktopItems()
    {
        var results = new List<DesktopShellItem>(192);
        if (SHGetDesktopFolder(out IShellFolder? desktop) != 0 || desktop == null)
        {
            return null;
        }

        try
        {
            int hr = desktop.EnumObjects(IntPtr.Zero, SHCONTF_FOLDERS | SHCONTF_NONFOLDERS, out IEnumIDList? enumList);
            if (hr != 0 || enumList == null) return null;

            try
            {
                IntPtr[] pidls = new IntPtr[1];
                while (enumList.Next(1, pidls, out uint fetched) == 0 && fetched == 1)
                {
                    IntPtr pidl = pidls[0];
                    if (pidl == IntPtr.Zero) continue;

                    try
                    {
                        string displayName = GetDisplayName(desktop, pidl, SHGDN_NORMAL);
                        string editingName = GetDisplayName(desktop, pidl, SHGDN_INFOLDER | SHGDN_FOREDITING);
                        string parsingName = GetDisplayName(desktop, pidl, SHGDN_FORPARSING);
                        if (string.IsNullOrEmpty(displayName))
                        {
                            displayName = Path.GetFileName(parsingName);
                        }
                        if (string.IsNullOrEmpty(editingName)) editingName = displayName;

                        uint attrs = SFGAO_FOLDER | SFGAO_STREAM;
                        IntPtr[] arr = [pidl];
                        desktop.GetAttributesOf(1, arr, ref attrs);
                        bool isFolder = (attrs & SFGAO_FOLDER) != 0 && (attrs & SFGAO_STREAM) == 0;
                        bool isRecycleBin = parsingName.Contains("645FF040-5081-101B-9F08-00AA002F954E", StringComparison.OrdinalIgnoreCase);

                        string? fullPath = null;
                        if (!string.IsNullOrEmpty(parsingName) &&
                            !parsingName.StartsWith("::", StringComparison.Ordinal) &&
                            (File.Exists(parsingName) || Directory.Exists(parsingName)))
                        {
                            fullPath = parsingName;
                        }

                        byte[] pidlBytes = CopyPidlToBytes(pidl);
                        if (pidlBytes.Length == 0) continue;

                        string key = BuildStableKey(fullPath, parsingName, pidlBytes);
                        results.Add(new DesktopShellItem
                        {
                            Key = key,
                            DisplayName = displayName,
                            EditingName = editingName,
                            ParsingName = parsingName,
                            FullPath = fullPath,
                            IsFolder = isFolder,
                            IsRecycleBin = isRecycleBin,
                            PidlBytes = pidlBytes
                        });
                    }
                    finally
                    {
                        Marshal.FreeCoTaskMem(pidl);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(enumList);
            }
        }
        catch (Exception ex)
        {
            DebugLogger.Log("Shell", $"EnumerateDesktopItems failed: {ex.Message}");
            return null;
        }
        finally
        {
            Marshal.ReleaseComObject(desktop);
        }

        return results;
    }

    private static string BuildStableKey(string? fullPath, string parsingName, byte[] pidlBytes)
    {
        if (!string.IsNullOrEmpty(fullPath)) return fullPath;
        if (!string.IsNullOrEmpty(parsingName)) return parsingName;
        return "pidl:" + Convert.ToBase64String(pidlBytes);
    }

    private static volatile Thread? _staShellThread;
    private static int _staShellThreadId;
    private static readonly ConcurrentQueue<Action> StaWorkQueue = new();
    private static readonly ManualResetEventSlim StaReady = new(false);
    private const uint WmAppShellWork = Win32.WM_APP + 91;

    /// <summary>
    /// Runs Shell open/verb actions on a dedicated STA thread with a real GetMessage pump so DDE/COM association verbs,
    /// UAC prompts and ShellExecuteEx dialogs work reliably without blocking the desktop UI thread.
    /// </summary>
    public static void QueueShellVerbOnStaThread(Action work)
    {
        EnsureShellStaThread();
        StaWorkQueue.Enqueue(work);
        int tid = Volatile.Read(ref _staShellThreadId);
        if (tid != 0) Win32.PostThreadMessage((uint)tid, WmAppShellWork, IntPtr.Zero, IntPtr.Zero);
    }

    private static void DrainStaWorkQueue()
    {
        while (StaWorkQueue.TryDequeue(out var job))
        {
            try { job(); } catch (Exception ex) { DebugLogger.Log("Shell", $"STA shell job failed: {ex.Message}"); }
        }
    }

    private static void EnsureShellStaThread()
    {
        if (_staShellThread != null) return;
        lock (StaWorkQueue)
        {
            if (_staShellThread != null) return;
            var t = new Thread(() =>
            {
                // Force creation of the Win32 thread message queue BEFORE signaling StaReady,
                // otherwise the very first PostThreadMessage can fail with ERROR_INVALID_THREAD_ID.
                Win32.PeekMessage(out _, IntPtr.Zero, 0, 0, Win32.PM_NOREMOVE);
                Volatile.Write(ref _staShellThreadId, (int)Win32.GetCurrentThreadId());
                StaReady.Set();
                DrainStaWorkQueue();
                while (true)
                {
                    int r = Win32.GetMessage(out Win32.MSG msg, IntPtr.Zero, 0, 0);
                    if (r <= 0) break;
                    if (msg.message == WmAppShellWork)
                    {
                        DrainStaWorkQueue();
                    }
                    else
                    {
                        Win32.TranslateMessage(ref msg);
                        Win32.DispatchMessage(ref msg);
                    }
                }
            })
            {
                Name = "LooongWindow.ShellStaWorker",
                IsBackground = true
            };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            StaReady.Wait(2000);
            _staShellThread = t;
        }
    }

    public static bool OpenItem(DesktopShellItem item, IntPtr ownerHwnd = default)
    {
        IntPtr pidl = AllocPidlFromBytes(item.PidlBytes);
        if (pidl == IntPtr.Zero) return false;

        try
        {
            var sei = new SHELLEXECUTEINFO
            {
                cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
                fMask = SEE_MASK_IDLIST,
                hwnd = ownerHwnd,
                lpIDList = pidl,
                nShow = SW_SHOWNORMAL
            };
            bool ok = ShellExecuteEx(ref sei);
            if (!ok && !string.IsNullOrEmpty(item.FullPath))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = item.FullPath,
                    UseShellExecute = true
                });
                return true;
            }
            return ok;
        }
        catch (Exception ex)
        {
            DebugLogger.Log("Shell", $"OpenItem('{item.DisplayName}') failed: {ex.Message}");
            return false;
        }
        finally
        {
            Marshal.FreeCoTaskMem(pidl);
        }
    }

    public static void ShowItemContextMenu(
        IntPtr ownerHwnd,
        IReadOnlyList<DesktopShellItem> items,
        Point screenPt,
        Action onRenameRequested,
        Func<Func<int, IntPtr, IntPtr, (bool Handled, IntPtr Result)>, IDisposable> installMenuMsgHook)
    {
        if (items.Count == 0) return;
        if (SHGetDesktopFolder(out IShellFolder? desktop) != 0 || desktop == null) return;

        var pidlList = new List<IntPtr>(items.Count);
        try
        {
            for (int i = 0; i < items.Count; i++)
            {
                IntPtr p = AllocPidlFromBytes(items[i].PidlBytes);
                if (p != IntPtr.Zero) pidlList.Add(p);
            }
            if (pidlList.Count == 0) return;
            IntPtr[] pidls = pidlList.ToArray();

            Guid iid = IID_IContextMenu;
            int hr = desktop.GetUIObjectOf(ownerHwnd, (uint)pidls.Length, pidls, ref iid, IntPtr.Zero, out object? cmObj);
            if (hr != 0 || cmObj == null)
            {
                DebugLogger.Log("Shell", $"GetUIObjectOf(IContextMenu) failed hr=0x{hr:X}");
                return;
            }

            try
            {
                bool shiftDown = (Control.ModifierKeys & Keys.Shift) != 0;
                uint flags = CMF_NORMAL | CMF_EXPLORE | (items.Count == 1 ? CMF_CANRENAME : 0u) | (shiftDown ? CMF_EXTENDEDVERBS : 0u);
                TrackAndInvokeContextMenu(
                    ownerHwnd,
                    (IContextMenu)cmObj,
                    screenPt,
                    flags,
                    workingDir: null,
                    interceptRename: items.Count == 1 ? onRenameRequested : null,
                    installMenuMsgHook);
            }
            finally
            {
                Marshal.ReleaseComObject(cmObj);
            }
        }
        catch (Exception ex)
        {
            DebugLogger.Log("Shell", $"ShowItemContextMenu failed: {ex.Message}");
        }
        finally
        {
            foreach (var p in pidlList)
            {
                if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p);
            }
            Marshal.ReleaseComObject(desktop);
        }
    }

    public enum DesktopSortMode
    {
        Name = 0,
        DateModified = 1,
        ItemType = 2,
        Size = 3
    }

    public enum DesktopIconSizePreset
    {
        Small = 0,
        Medium = 1,
        Large = 2
    }

    public sealed record BackgroundMenuCallbacks(
        bool IsChinese,
        DesktopIconSizePreset CurrentSizePreset,
        Action<DesktopIconSizePreset> OnSetIconSize,
        Action<DesktopSortMode> OnSort,
        Action OnRefresh);

    /// <summary>
    /// Pre-warms Windows Shell context menu extensions on the background STA thread after startup so the user's
    /// first right-click opens quickly instead of stalling ~1s cold-loading third-party Shell extensions.
    /// </summary>
    public static void WarmupContextMenuExtensions()
    {
        if (SHGetDesktopFolder(out IShellFolder? desktop) != 0 || desktop == null) return;
        try
        {
            Guid iid = IID_IContextMenu;
            if (desktop.CreateViewObject(IntPtr.Zero, ref iid, out object? cmObj) != 0 || cmObj == null) return;
            try
            {
                var cm = (IContextMenu)cmObj;
                IntPtr hMenu = CreatePopupMenu();
                if (hMenu != IntPtr.Zero)
                {
                    try { cm.QueryContextMenu(hMenu, 0, 1, 0x7E00, CMF_NORMAL | CMF_EXPLORE); }
                    finally { DestroyMenu(hMenu); }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(cmObj);
            }
        }
        catch { }
        finally
        {
            Marshal.ReleaseComObject(desktop);
        }
    }

    public static void ShowBackgroundContextMenu(
        IntPtr ownerHwnd,
        Point screenPt,
        Func<Func<int, IntPtr, IntPtr, (bool Handled, IntPtr Result)>, IDisposable> installMenuMsgHook,
        BackgroundMenuCallbacks? canvasMenu = null)
    {
        if (SHGetDesktopFolder(out IShellFolder? desktop) != 0 || desktop == null) return;

        try
        {
            Guid iid = IID_IContextMenu;
            int hr = desktop.CreateViewObject(ownerHwnd, ref iid, out object? cmObj);
            if (hr != 0 || cmObj == null)
            {
                DebugLogger.Log("Shell", $"CreateViewObject(IContextMenu) failed hr=0x{hr:X}");
                return;
            }

            try
            {
                bool shiftDown = (Control.ModifierKeys & Keys.Shift) != 0;
                uint flags = CMF_NORMAL | CMF_EXPLORE | (shiftDown ? CMF_EXTENDEDVERBS : 0u);
                string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                TrackAndInvokeContextMenu(
                    ownerHwnd,
                    (IContextMenu)cmObj,
                    screenPt,
                    flags,
                    workingDir: desktopDir,
                    interceptRename: null,
                    installMenuMsgHook,
                    canvasMenu);
            }
            finally
            {
                Marshal.ReleaseComObject(cmObj);
            }
        }
        catch (Exception ex)
        {
            DebugLogger.Log("Shell", $"ShowBackgroundContextMenu failed: {ex.Message}");
        }
        finally
        {
            Marshal.ReleaseComObject(desktop);
        }
    }

    public static void InvokeItemVerb(IntPtr ownerHwnd, IReadOnlyList<DesktopShellItem> items, string verb)
    {
        if (items.Count == 0) return;
        if (SHGetDesktopFolder(out IShellFolder? desktop) != 0 || desktop == null) return;

        var pidlList = new List<IntPtr>(items.Count);
        try
        {
            for (int i = 0; i < items.Count; i++)
            {
                IntPtr p = AllocPidlFromBytes(items[i].PidlBytes);
                if (p != IntPtr.Zero) pidlList.Add(p);
            }
            if (pidlList.Count == 0) return;
            IntPtr[] pidls = pidlList.ToArray();
            Guid iid = IID_IContextMenu;
            if (desktop.GetUIObjectOf(ownerHwnd, (uint)pidls.Length, pidls, ref iid, IntPtr.Zero, out object? cmObj) != 0 || cmObj == null)
                return;

            try
            {
                var cm = (IContextMenu)cmObj;
                IntPtr hMenu = CreatePopupMenu();
                try
                {
                    cm.QueryContextMenu(hMenu, 0, 1, 0x7FFF, CMF_NORMAL);
                    InvokeVerbInternal(ownerHwnd, cm, verb, workingDir: null);
                }
                finally
                {
                    DestroyMenu(hMenu);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(cmObj);
            }
        }
        catch (Exception ex)
        {
            DebugLogger.Log("Shell", $"InvokeItemVerb('{verb}') failed: {ex.Message}");
        }
        finally
        {
            foreach (var p in pidlList) if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p);
            Marshal.ReleaseComObject(desktop);
        }
    }

    public static void InvokeBackgroundVerb(IntPtr ownerHwnd, string verb)
    {
        if (SHGetDesktopFolder(out IShellFolder? desktop) != 0 || desktop == null) return;
        try
        {
            Guid iid = IID_IContextMenu;
            if (desktop.CreateViewObject(ownerHwnd, ref iid, out object? cmObj) != 0 || cmObj == null) return;
            try
            {
                var cm = (IContextMenu)cmObj;
                IntPtr hMenu = CreatePopupMenu();
                try
                {
                    cm.QueryContextMenu(hMenu, 0, 1, 0x7FFF, CMF_NORMAL);
                    string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                    InvokeVerbInternal(ownerHwnd, cm, verb, desktopDir);
                }
                finally
                {
                    DestroyMenu(hMenu);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(cmObj);
            }
        }
        catch (Exception ex)
        {
            DebugLogger.Log("Shell", $"InvokeBackgroundVerb('{verb}') failed: {ex.Message}");
        }
        finally
        {
            Marshal.ReleaseComObject(desktop);
        }
    }

    public static uint StartOleDragOut(IntPtr ownerHwnd, IReadOnlyList<DesktopShellItem> items)
    {
        if (items.Count == 0) return 0;
        if (SHGetDesktopFolder(out IShellFolder? desktop) != 0 || desktop == null) return 0;

        var pidlList = new List<IntPtr>(items.Count);
        try
        {
            for (int i = 0; i < items.Count; i++)
            {
                IntPtr p = AllocPidlFromBytes(items[i].PidlBytes);
                if (p != IntPtr.Zero) pidlList.Add(p);
            }
            if (pidlList.Count == 0) return 0;
            IntPtr[] pidls = pidlList.ToArray();
            Guid iid = IID_IDataObject;
            int hr = desktop.GetUIObjectOf(ownerHwnd, (uint)pidls.Length, pidls, ref iid, IntPtr.Zero, out object? dataObj);
            if (hr != 0 || dataObj == null) return 0;

            try
            {
                IntPtr pDataObj = Marshal.GetIUnknownForObject(dataObj);
                try
                {
                    SHDoDragDrop(ownerHwnd, pDataObj, IntPtr.Zero, DROPEFFECT_COPY | DROPEFFECT_MOVE | DROPEFFECT_LINK, out uint effect);
                    return effect;
                }
                finally
                {
                    Marshal.Release(pDataObj);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(dataObj);
            }
        }
        catch (Exception ex)
        {
            DebugLogger.Log("Shell", $"StartOleDragOut failed: {ex.Message}");
            return 0;
        }
        finally
        {
            foreach (var p in pidlList) if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p);
            Marshal.ReleaseComObject(desktop);
        }
    }

    public static bool DeleteItems(IntPtr ownerHwnd, IReadOnlyList<DesktopShellItem> items, bool permanent)
    {
        var paths = items.Where(i => !string.IsNullOrEmpty(i.FullPath)).Select(i => i.FullPath!).ToList();
        if (paths.Count == 0) return false;

        string doubleNull = string.Join('\0', paths) + "\0\0";
        var op = new SHFILEOPSTRUCTW
        {
            hwnd = ownerHwnd,
            wFunc = FO_DELETE,
            pFrom = doubleNull,
            fFlags = permanent ? (ushort)0 : FOF_ALLOWUNDO
        };

        int res = SHFileOperationW(ref op);
        return res == 0 && !op.fAnyOperationsAborted;
    }

    public static bool MoveOrCopyFilesToFolder(IntPtr ownerHwnd, IReadOnlyList<string> sourcePaths, string destFolder, bool copy)
    {
        if (sourcePaths.Count == 0 || !Directory.Exists(destFolder)) return false;

        string from = string.Join('\0', sourcePaths) + "\0\0";
        string to = destFolder + "\0\0";
        var op = new SHFILEOPSTRUCTW
        {
            hwnd = ownerHwnd,
            wFunc = copy ? FO_COPY : FO_MOVE,
            pFrom = from,
            pTo = to,
            fFlags = FOF_ALLOWUNDO
        };

        int res = SHFileOperationW(ref op);
        return res == 0 && !op.fAnyOperationsAborted;
    }

    public static bool RenameItem(IntPtr ownerHwnd, DesktopShellItem item, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName)) return false;
        if (SHGetDesktopFolder(out IShellFolder? desktop) != 0 || desktop == null) return false;

        IntPtr pidl = AllocPidlFromBytes(item.PidlBytes);
        if (pidl == IntPtr.Zero)
        {
            Marshal.ReleaseComObject(desktop);
            return false;
        }

        try
        {
            int hr = desktop.SetNameOf(ownerHwnd, pidl, newName, SHGDN_INFOLDER, out IntPtr newPidl);
            if (hr == 0)
            {
                if (newPidl != IntPtr.Zero)
                {
                    item.PidlBytes = CopyPidlToBytes(newPidl);
                    item.DisplayName = GetDisplayName(desktop, newPidl, SHGDN_NORMAL);
                    item.EditingName = GetDisplayName(desktop, newPidl, SHGDN_INFOLDER | SHGDN_FOREDITING);
                    string newParsing = GetDisplayName(desktop, newPidl, SHGDN_FORPARSING);
                    if (!string.IsNullOrEmpty(newParsing))
                    {
                        item.ParsingName = newParsing;
                        item.Key = newParsing;
                        if (!newParsing.StartsWith("::", StringComparison.Ordinal) &&
                            (File.Exists(newParsing) || Directory.Exists(newParsing)))
                        {
                            item.FullPath = newParsing;
                        }
                    }
                    Marshal.FreeCoTaskMem(newPidl);
                }
                else
                {
                    item.DisplayName = newName;
                    item.EditingName = newName;
                    if (!string.IsNullOrEmpty(item.FullPath))
                    {
                        string? dir = Path.GetDirectoryName(item.FullPath);
                        if (!string.IsNullOrEmpty(dir))
                        {
                            string candidate = Path.Combine(dir, newName);
                            if (File.Exists(candidate) || Directory.Exists(candidate))
                            {
                                item.FullPath = candidate;
                                item.ParsingName = candidate;
                                item.Key = candidate;
                            }
                        }
                    }
                }
                return true;
            }
            DebugLogger.Log("Shell", $"SetNameOf('{item.DisplayName}' -> '{newName}') failed hr=0x{hr:X}");
            return false;
        }
        catch (Exception ex)
        {
            DebugLogger.Log("Shell", $"RenameItem failed: {ex.Message}");
            return false;
        }
        finally
        {
            Marshal.FreeCoTaskMem(pidl);
            Marshal.ReleaseComObject(desktop);
        }
    }

    /// <summary>
    /// Physical icon size (in monitor pixels) reported by Explorer's desktop IFolderView2::GetViewModeAndIconSize
    /// (Explorer is PerMonitorV2-aware, so this value is ALREADY DPI-scaled, e.g. 60/81/96/120).
    /// </summary>
    public static int LastQueriedDesktopIconSizePx { get; private set; }

    /// <summary>
    /// Returns the native desktop icon title font family from SPI_GETICONTITLELOGFONT (e.g. "Microsoft YaHei UI" on zh-CN Win11).
    /// </summary>
    public static string GetDesktopIconTitleFontName(uint dpi)
    {
        if (dpi == 0) dpi = 96;
        var lf = new LOGFONTW();
        if (SystemParametersInfoForDpi(SPI_GETICONTITLELOGFONT, (uint)Marshal.SizeOf<LOGFONTW>(), ref lf, 0, dpi) &&
            !string.IsNullOrWhiteSpace(lf.lfFaceName))
        {
            return lf.lfFaceName;
        }
        return "Segoe UI";
    }

    /// <summary>
    /// Renders a high-DPI native Shell thumbnail/icon + genuine Windows 11 UxTheme DrawThemeTextEx label into premultiplied
    /// 32bpp BGRA using SPI_GETICONTITLELOGFONT (exact native font, ClearType/DirectWrite sharpness, shadow, and 2-line wrap).
    /// </summary>
    public static unsafe byte[]? RenderFallbackSpriteBgra(DesktopShellItem item, int width, int height, uint dpi, int desktopIconSizePx = 0)
    {
        if (width <= 16 || height <= 16) return null;
        if (dpi == 0) dpi = 96;

        IntPtr hBitmap = IntPtr.Zero;
        IntPtr pidl = AllocPidlFromBytes(item.PidlBytes);
        int defaultIconSize = LastQueriedDesktopIconSizePx > 0
            ? LastQueriedDesktopIconSizePx
            : (int)Math.Round(48.0 * dpi / 96.0);
        int maxIconW = Math.Max(24, width - 4);
        int iconSize = Math.Clamp(desktopIconSizePx > 0 ? desktopIconSizePx : defaultIconSize, 24, Math.Min(256, maxIconW));

        IntPtr memDc = IntPtr.Zero;
        IntPtr dib = IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;
        IntPtr dibBits = IntPtr.Zero;

        try
        {
            if (pidl != IntPtr.Zero)
            {
                Guid iid = IID_IShellItemImageFactory;
                if (SHCreateItemFromIDList(pidl, ref iid, out IShellItemImageFactory? factory) == 0 && factory != null)
                {
                    try
                    {
                        var sz = new SIZE { cx = iconSize, cy = iconSize };
                        // 0x00000000 = SIIGBF_RESIZETOFIT (real thumbnails for images/videos, crisp icons for apps/shortcuts)
                        if (factory.GetImage(sz, 0x00, out hBitmap) != 0)
                        {
                            factory.GetImage(sz, 0x04 /* SIIGBF_ICONONLY */, out hBitmap);
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(factory);
                    }
                }
            }

            // Create a 32bpp top-down DIB section so both GDI+ thumbnail drawing and native Win32 DrawThemeTextEx
            // render directly into the same premultiplied BGRA surface with full alpha fidelity.
            var bmi = new Win32.BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<Win32.BITMAPINFOHEADER>();
            bmi.bmiHeader.biWidth = width;
            bmi.bmiHeader.biHeight = -height;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;

            memDc = Win32.CreateCompatibleDC(IntPtr.Zero);
            dib = Win32.CreateDIBSection(memDc, ref bmi, 0, out dibBits, IntPtr.Zero, 0);
            if (memDc == IntPtr.Zero || dib == IntPtr.Zero || dibBits == IntPtr.Zero) return null;
            oldObj = Win32.SelectObject(memDc, dib);
            NativeMemory.Clear((void*)dibBits, (nuint)width * (nuint)height * 4u);

            int topPad = Math.Max(2, (int)Math.Round(3.0 * dpi / 96.0));
            if (hBitmap != IntPtr.Zero)
            {
                using var iconBmp = HBitmapToAlphaBitmap(hBitmap);
                if (iconBmp != null && iconBmp.Width > 0 && iconBmp.Height > 0)
                {
                    using var surface = new Bitmap(width, height, width * 4, PixelFormat.Format32bppPArgb, dibBits);
                    using var g = Graphics.FromImage(surface);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                    // Aspect-preserving fit & bottom-aligned inside the iconSize×iconSize slot (matches Win11 Explorer!).
                    double scale = Math.Min(iconSize / (double)iconBmp.Width, iconSize / (double)iconBmp.Height);
                    if (scale > 1.0) scale = 1.0;
                    int drawW = Math.Max(1, (int)Math.Round(iconBmp.Width * scale));
                    int drawH = Math.Max(1, (int)Math.Round(iconBmp.Height * scale));
                    int ix = (width - drawW) / 2;
                    int iy = topPad + (iconSize - drawH);
                    g.DrawImage(iconBmp, ix, iy, drawW, drawH);

                    // Draw genuine Windows 11 shortcut arrow overlay for .lnk / .url shortcuts
                    if (!string.IsNullOrEmpty(item.FullPath) &&
                        (item.FullPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ||
                         item.FullPath.EndsWith(".url", StringComparison.OrdinalIgnoreCase)))
                    {
                        DrawShortcutOverlayBadge(g, ix, iy, drawW, drawH, iconSize);
                    }
                }
            }

            int labelGap = Math.Max(3, (int)Math.Round(4.0 * dpi / 96.0));
            int textTop = topPad + iconSize + labelGap;

            bool drewNativeText = TryDrawNativeThemeLabel(dibBits, item.DisplayName, width, height, textTop, dpi);
            if (!drewNativeText)
            {
                // Fallback if UxTheme is unavailable (e.g. high-contrast / headless session).
                using var surface = new Bitmap(width, height, width * 4, PixelFormat.Format32bppPArgb, dibBits);
                using var g = Graphics.FromImage(surface);
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                float fontPx = (float)(12.0 * dpi / 96.0);
                using var font = new Font(GetDesktopIconTitleFontName(dpi), fontPx, FontStyle.Regular, GraphicsUnit.Pixel);
                using var sf = new StringFormat
                {
                    Alignment = StringAlignment.Center,
                    LineAlignment = StringAlignment.Near,
                    Trimming = StringTrimming.EllipsisCharacter,
                    FormatFlags = StringFormatFlags.LineLimit
                };
                float lineH = font.GetHeight(g);
                float maxTextH = Math.Min(Math.Max(lineH + 2f, height - textTop - 1f), lineH * 2.15f + 2f);
                var textRect = new RectangleF(1, textTop, Math.Max(8, width - 2), Math.Max(16f, maxTextH));
                using var shadowMain = new SolidBrush(Color.FromArgb(200, 0, 0, 0));
                g.DrawString(item.DisplayName, font, shadowMain, new RectangleF(textRect.X, textRect.Y + 1.0f, textRect.Width, textRect.Height), sf);
                using var textBrush = new SolidBrush(Color.White);
                g.DrawString(item.DisplayName, font, textBrush, textRect, sf);
            }

            Win32.GdiFlush();
            byte[] buffer = new byte[width * height * 4];
            Marshal.Copy(dibBits, buffer, 0, buffer.Length);
            return buffer;
        }
        catch (Exception ex)
        {
            DebugLogger.Log("Shell", $"RenderFallbackSpriteBgra('{item.DisplayName}') failed: {ex.Message}");
            return null;
        }
        finally
        {
            if (memDc != IntPtr.Zero)
            {
                if (oldObj != IntPtr.Zero) Win32.SelectObject(memDc, oldObj);
                if (dib != IntPtr.Zero) DeleteObject(dib);
                Win32.DeleteDC(memDc);
            }
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (pidl != IntPtr.Zero) Marshal.FreeCoTaskMem(pidl);
        }
    }

    private static void DrawShortcutOverlayBadge(Graphics g, int ix, int iy, int drawW, int drawH, int iconSize)
    {
        var sii = new SHSTOCKICONINFO { cbSize = (uint)Marshal.SizeOf<SHSTOCKICONINFO>() };
        if (SHGetStockIconInfo(SIID_LINK, SHGSI_ICON | SHGSI_LARGEICON, ref sii) != 0 || sii.hIcon == IntPtr.Zero)
            return;
        try
        {
            using var icon = Icon.FromHandle(sii.hIcon);
            using var badgeBmp = icon.ToBitmap();
            int badgeSize = Math.Clamp((int)Math.Round(iconSize * 0.42), 14, 48);
            int bx = ix;
            int by = iy + drawH - badgeSize;
            g.DrawImage(badgeBmp, bx, by, badgeSize, badgeSize);
        }
        catch { }
        finally
        {
            DestroyIcon(sii.hIcon);
        }
    }

    private static unsafe bool TryDrawNativeThemeLabel(IntPtr dstDibBits, string text, int width, int height, int textTop, uint dpi)
    {
        if (string.IsNullOrEmpty(text) || textTop >= height - 4) return true;

        IntPtr hTheme = OpenThemeData(IntPtr.Zero, "Explorer::ListView");
        if (hTheme == IntPtr.Zero) hTheme = OpenThemeData(IntPtr.Zero, "Window");
        if (hTheme == IntPtr.Zero) return false;

        int padTop = 2;
        int dstStartY = Math.Max(0, textTop - padTop);
        int labelH = height - dstStartY;
        if (labelH <= 8)
        {
            CloseThemeData(hTheme);
            return false;
        }

        IntPtr textDc = IntPtr.Zero;
        IntPtr textDib = IntPtr.Zero;
        IntPtr oldBmp = IntPtr.Zero;
        IntPtr hFont = IntPtr.Zero;
        IntPtr oldFont = IntPtr.Zero;
        try
        {
            var bmi = new Win32.BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<Win32.BITMAPINFOHEADER>();
            bmi.bmiHeader.biWidth = width;
            bmi.bmiHeader.biHeight = -labelH;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;

            textDc = Win32.CreateCompatibleDC(IntPtr.Zero);
            textDib = Win32.CreateDIBSection(textDc, ref bmi, 0, out IntPtr textBits, IntPtr.Zero, 0);
            if (textDc == IntPtr.Zero || textDib == IntPtr.Zero || textBits == IntPtr.Zero) return false;
            oldBmp = Win32.SelectObject(textDc, textDib);
            NativeMemory.Clear((void*)textBits, (nuint)width * (nuint)labelH * 4u);

            var lf = new LOGFONTW();
            if (!SystemParametersInfoForDpi(SPI_GETICONTITLELOGFONT, (uint)Marshal.SizeOf<LOGFONTW>(), ref lf, 0, dpi) ||
                string.IsNullOrWhiteSpace(lf.lfFaceName))
            {
                lf.lfHeight = -(int)Math.Round(12.0 * dpi / 96.0);
                lf.lfWeight = 400;
                lf.lfFaceName = "Microsoft YaHei UI";
            }
            hFont = CreateFontIndirectW(ref lf);
            if (hFont == IntPtr.Zero) return false;
            oldFont = Win32.SelectObject(textDc, hFont);

            int fontPx = Math.Max(10, Math.Abs(lf.lfHeight));
            int twoLinesH = (int)Math.Ceiling(fontPx * 2.55) + 4;
            int localTop = textTop - dstStartY;
            int localBottom = Math.Min(labelH - 2, localTop + twoLinesH);
            var rc = new Win32.RECT { Left = 3, Top = localTop, Right = Math.Max(10, width - 3), Bottom = Math.Max(localTop + fontPx + 4, localBottom) };

            // Omit DT_EDITCONTROL so unspaced ASCII filenames stay 1-line with '...' while CJK/spaced names wrap to 2 lines (matches Win11 SysListView32).
            const uint dtFlags = DT_CENTER | DT_TOP | DT_WORDBREAK | DT_END_ELLIPSIS | DT_NOPREFIX;
            var opts = new DTTOPTS
            {
                dwSize = Marshal.SizeOf<DTTOPTS>(),
                dwFlags = DTT_COMPOSITED | DTT_TEXTCOLOR,
                crText = 0x00FFFFFF
            };

            int hr = DrawThemeTextEx(hTheme, textDc, 0, 0, text, -1, dtFlags, ref rc, ref opts);
            if (hr != 0) return false;
            Win32.GdiFlush();

            // Composite comctl32 DrawShadowText-equivalent 5x5 Gaussian dark halo (shifted +1px Y) under crisp white glyphs.
            // Kernel weights: [1, 4, 6, 4, 1] x [1, 4, 6, 4, 1] (sum = 256).
            ReadOnlySpan<int> k = stackalloc int[5] { 1, 4, 6, 4, 1 };
            byte* src = (byte*)textBits;
            byte* dst = (byte*)dstDibBits;
            int stride = width * 4;

            // Separable 5-tap horizontal then vertical blur on alpha channel
            byte[] horiz = new byte[width * labelH];
            for (int y = 0; y < labelH; y++)
            {
                int rowOff = y * stride;
                int hRow = y * width;
                for (int x = 0; x < width; x++)
                {
                    int acc = 0;
                    for (int dx = -2; dx <= 2; dx++)
                    {
                        int sx = x + dx;
                        if ((uint)sx < (uint)width)
                        {
                            acc += src[rowOff + sx * 4 + 3] * k[dx + 2];
                        }
                    }
                    horiz[hRow + x] = (byte)((acc + 8) >> 4);
                }
            }

            for (int y = 0; y < labelH; y++)
            {
                int srcRow = y * stride;
                int dstRow = (dstStartY + y) * stride;
                for (int x = 0; x < width; x++)
                {
                    // Shift shadow +1px down (sample source at y - 1)
                    int syCenter = y - 1;
                    int acc = 0;
                    for (int dy = -2; dy <= 2; dy++)
                    {
                        int sy = syCenter + dy;
                        if ((uint)sy < (uint)labelH)
                        {
                            acc += horiz[sy * width + x] * k[dy + 2];
                        }
                    }
                    int blurA = (acc + 8) >> 4;
                    int shadowA = Math.Min(244, (blurA * 255) >> 7);

                    int sp = srcRow + x * 4;
                    int tb = src[sp];
                    int tg = src[sp + 1];
                    int tr = src[sp + 2];
                    int ta = src[sp + 3];

                    int outA = ta + ((shadowA * (255 - ta) + 127) / 255);
                    if (outA == 0) continue;

                    // Porter-Duff Source-Over onto destination DIB (in case shadow touches icon bottom edge)
                    int dp = dstRow + x * 4;
                    int invOut = 255 - outA;
                    dst[dp] = (byte)Math.Min(255, tb + ((dst[dp] * invOut + 127) / 255));
                    dst[dp + 1] = (byte)Math.Min(255, tg + ((dst[dp + 1] * invOut + 127) / 255));
                    dst[dp + 2] = (byte)Math.Min(255, tr + ((dst[dp + 2] * invOut + 127) / 255));
                    dst[dp + 3] = (byte)Math.Min(255, outA + ((dst[dp + 3] * invOut + 127) / 255));
                }
            }

            return true;
        }
        finally
        {
            if (oldFont != IntPtr.Zero && textDc != IntPtr.Zero) Win32.SelectObject(textDc, oldFont);
            if (hFont != IntPtr.Zero) DeleteObject(hFont);
            if (oldBmp != IntPtr.Zero && textDc != IntPtr.Zero) Win32.SelectObject(textDc, oldBmp);
            if (textDib != IntPtr.Zero) DeleteObject(textDib);
            if (textDc != IntPtr.Zero) Win32.DeleteDC(textDc);
            CloseThemeData(hTheme);
        }
    }

    private const uint CmdCanvasViewLarge = 0x7F01;
    private const uint CmdCanvasViewMedium = 0x7F02;
    private const uint CmdCanvasViewSmall = 0x7F03;
    private const uint CmdCanvasSortName = 0x7F04;
    private const uint CmdCanvasSortDate = 0x7F05;
    private const uint CmdCanvasSortType = 0x7F06;
    private const uint CmdCanvasSortSize = 0x7F07;
    private const uint CmdCanvasRefresh = 0x7F08;

    private static void TrackAndInvokeContextMenu(
        IntPtr ownerHwnd,
        IContextMenu cm,
        Point screenPt,
        uint queryFlags,
        string? workingDir,
        Action? interceptRename,
        Func<Func<int, IntPtr, IntPtr, (bool Handled, IntPtr Result)>, IDisposable> installMenuMsgHook,
        BackgroundMenuCallbacks? canvasMenu = null)
    {
        IntPtr hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero) return;

        IContextMenu2? cm2 = cm as IContextMenu2;
        IContextMenu3? cm3 = cm as IContextMenu3;

        try
        {
            cm.QueryContextMenu(hMenu, 0, 1, 0x7E00, queryFlags);

            if (canvasMenu != null)
            {
                bool zh = canvasMenu.IsChinese;
                IntPtr hViewSub = CreatePopupMenu();
                if (hViewSub != IntPtr.Zero)
                {
                    AppendMenuW(hViewSub, MF_STRING, CmdCanvasViewLarge, zh ? "大图标(&R)" : "&Large icons");
                    AppendMenuW(hViewSub, MF_STRING, CmdCanvasViewMedium, zh ? "中等图标(&M)" : "&Medium icons");
                    AppendMenuW(hViewSub, MF_STRING, CmdCanvasViewSmall, zh ? "小图标(&N)" : "S&mall icons");
                    uint checkedId = canvasMenu.CurrentSizePreset switch
                    {
                        DesktopIconSizePreset.Large => CmdCanvasViewLarge,
                        DesktopIconSizePreset.Small => CmdCanvasViewSmall,
                        _ => CmdCanvasViewMedium
                    };
                    CheckMenuRadioItem(hViewSub, CmdCanvasViewLarge, CmdCanvasViewSmall, checkedId, MF_BYCOMMAND);
                }

                IntPtr hSortSub = CreatePopupMenu();
                if (hSortSub != IntPtr.Zero)
                {
                    AppendMenuW(hSortSub, MF_STRING, CmdCanvasSortName, zh ? "名称(&N)" : "&Name");
                    AppendMenuW(hSortSub, MF_STRING, CmdCanvasSortSize, zh ? "大小(&S)" : "&Size");
                    AppendMenuW(hSortSub, MF_STRING, CmdCanvasSortType, zh ? "项目类型(&I)" : "&Item type");
                    AppendMenuW(hSortSub, MF_STRING, CmdCanvasSortDate, zh ? "修改日期(&D)" : "&Date modified");
                }

                uint pos = 0;
                if (hViewSub != IntPtr.Zero)
                    InsertMenuW(hMenu, pos++, MF_BYPOSITION | MF_POPUP, (nuint)hViewSub.ToInt64(), zh ? "查看(&V)" : "&View");
                if (hSortSub != IntPtr.Zero)
                    InsertMenuW(hMenu, pos++, MF_BYPOSITION | MF_POPUP, (nuint)hSortSub.ToInt64(), zh ? "排序方式(&O)" : "S&ort by");
                InsertMenuW(hMenu, pos++, MF_BYPOSITION | MF_STRING, CmdCanvasRefresh, zh ? "刷新(&E)\tF5" : "R&efresh\tF5");
                InsertMenuW(hMenu, pos, MF_BYPOSITION | MF_SEPARATOR, 0, null);
            }

            uint cmd;
            using (installMenuMsgHook((msg, wParam, lParam) =>
            {
                if (msg == WM_INITMENUPOPUP || msg == WM_DRAWITEM || msg == WM_MEASUREITEM || msg == WM_MENUCHAR)
                {
                    if (cm3 != null)
                    {
                        if (cm3.HandleMenuMsg2((uint)msg, wParam, lParam, out IntPtr res) == 0)
                        {
                            return (true, res);
                        }
                    }
                    else if (cm2 != null && msg != WM_MENUCHAR)
                    {
                        if (cm2.HandleMenuMsg((uint)msg, wParam, lParam) == 0)
                        {
                            return (true, IntPtr.Zero);
                        }
                    }
                }
                return (false, IntPtr.Zero);
            }))
            {
                SetForegroundWindow(ownerHwnd);
                cmd = TrackPopupMenuEx(hMenu, TPM_LEFTALIGN | TPM_RIGHTBUTTON | TPM_RETURNCMD, screenPt.X, screenPt.Y, ownerHwnd, IntPtr.Zero);
                PostMessage(ownerHwnd, 0x0000 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero);
            }

            if (canvasMenu != null && cmd >= CmdCanvasViewLarge && cmd <= CmdCanvasRefresh)
            {
                switch (cmd)
                {
                    case CmdCanvasViewLarge: canvasMenu.OnSetIconSize(DesktopIconSizePreset.Large); break;
                    case CmdCanvasViewMedium: canvasMenu.OnSetIconSize(DesktopIconSizePreset.Medium); break;
                    case CmdCanvasViewSmall: canvasMenu.OnSetIconSize(DesktopIconSizePreset.Small); break;
                    case CmdCanvasSortName: canvasMenu.OnSort(DesktopSortMode.Name); break;
                    case CmdCanvasSortDate: canvasMenu.OnSort(DesktopSortMode.DateModified); break;
                    case CmdCanvasSortType: canvasMenu.OnSort(DesktopSortMode.ItemType); break;
                    case CmdCanvasSortSize: canvasMenu.OnSort(DesktopSortMode.Size); break;
                    case CmdCanvasRefresh: canvasMenu.OnRefresh(); break;
                }
                return;
            }

            if (cmd >= 1)
            {
                uint idOffset = cmd - 1;
                if (interceptRename != null)
                {
                    string verb = TryGetCommandVerb(cm, idOffset);
                    if (string.Equals(verb, "rename", StringComparison.OrdinalIgnoreCase))
                    {
                        interceptRename();
                        return;
                    }
                }

                var ici = new CMINVOKECOMMANDINFOEX
                {
                    cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFOEX>(),
                    fMask = CMIC_MASK_UNICODE | CMIC_MASK_PTINVOKE,
                    hwnd = ownerHwnd,
                    lpVerb = (IntPtr)idOffset,
                    lpVerbW = (IntPtr)idOffset,
                    nShow = SW_SHOWNORMAL,
                    ptInvoke = new POINT { X = screenPt.X, Y = screenPt.Y }
                };

                IntPtr dirPtr = IntPtr.Zero;
                try
                {
                    if (!string.IsNullOrEmpty(workingDir))
                    {
                        dirPtr = Marshal.StringToHGlobalUni(workingDir);
                        ici.lpDirectoryW = dirPtr;
                    }
                    cm.InvokeCommand(ref ici);
                }
                finally
                {
                    if (dirPtr != IntPtr.Zero) Marshal.FreeHGlobal(dirPtr);
                }
            }
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    private static void InvokeVerbInternal(IntPtr ownerHwnd, IContextMenu cm, string verb, string? workingDir)
    {
        IntPtr verbAnsi = Marshal.StringToHGlobalAnsi(verb);
        IntPtr verbUni = Marshal.StringToHGlobalUni(verb);
        IntPtr dirUni = string.IsNullOrEmpty(workingDir) ? IntPtr.Zero : Marshal.StringToHGlobalUni(workingDir);
        try
        {
            var ici = new CMINVOKECOMMANDINFOEX
            {
                cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFOEX>(),
                fMask = CMIC_MASK_UNICODE,
                hwnd = ownerHwnd,
                lpVerb = verbAnsi,
                lpVerbW = verbUni,
                lpDirectoryW = dirUni,
                nShow = SW_SHOWNORMAL
            };
            cm.InvokeCommand(ref ici);
        }
        finally
        {
            Marshal.FreeHGlobal(verbAnsi);
            Marshal.FreeHGlobal(verbUni);
            if (dirUni != IntPtr.Zero) Marshal.FreeHGlobal(dirUni);
        }
    }

    private static unsafe Bitmap? HBitmapToAlphaBitmap(IntPtr hBitmap)
    {
        if (WideWindow.Interop.Win32.GetObject(hBitmap, Marshal.SizeOf<WideWindow.Interop.Win32.BITMAP>(), out var bm) == 0 ||
            bm.bmWidth <= 0 || bm.bmHeight <= 0)
        {
            return null;
        }

        int w = bm.bmWidth;
        int h = bm.bmHeight;
        int stride = w * 4;
        byte[] raw = new byte[stride * h];

        var bmi = new WideWindow.Interop.Win32.BITMAPINFO();
        bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<WideWindow.Interop.Win32.BITMAPINFOHEADER>();
        bmi.bmiHeader.biWidth = w;
        bmi.bmiHeader.biHeight = -h; // top-down
        bmi.bmiHeader.biPlanes = 1;
        bmi.bmiHeader.biBitCount = 32;
        bmi.bmiHeader.biCompression = 0; // BI_RGB

        IntPtr hdc = WideWindow.Interop.Win32.CreateCompatibleDC(IntPtr.Zero);
        if (hdc == IntPtr.Zero) return null;
        try
        {
            fixed (byte* pRaw = raw)
            {
                int lines = WideWindow.Interop.Win32.GetDIBits(hdc, hBitmap, 0, (uint)h, (IntPtr)pRaw, ref bmi, 0);
                if (lines <= 0) return null;
            }
        }
        finally
        {
            WideWindow.Interop.Win32.DeleteDC(hdc);
        }

        bool hasAlpha = false;
        for (int i = 3; i < raw.Length; i += 4)
        {
            if (raw[i] != 0)
            {
                hasAlpha = true;
                break;
            }
        }

        var fmt = hasAlpha ? PixelFormat.Format32bppArgb : PixelFormat.Format32bppRgb;
        var bmp = new Bitmap(w, h, fmt);
        var bits = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, fmt);
        try
        {
            for (int y = 0; y < h; y++)
            {
                Marshal.Copy(raw, y * stride, IntPtr.Add(bits.Scan0, y * bits.Stride), stride);
            }
        }
        finally
        {
            bmp.UnlockBits(bits);
        }
        return bmp;
    }

    private static string TryGetCommandVerb(IContextMenu cm, uint idOffset)
    {
        var sb = new StringBuilder(128);
        int hr = cm.GetCommandString((UIntPtr)idOffset, GCS_VERBW, IntPtr.Zero, sb, (uint)sb.Capacity);
        return hr == 0 ? sb.ToString() : string.Empty;
    }

    private static string GetDisplayName(IShellFolder folder, IntPtr pidl, uint flags)
    {
        if (folder.GetDisplayNameOf(pidl, flags, out STRRET strret) != 0) return string.Empty;
        if (StrRetToBSTR(ref strret, pidl, out IntPtr bstr) == 0 && bstr != IntPtr.Zero)
        {
            try
            {
                return Marshal.PtrToStringBSTR(bstr);
            }
            finally
            {
                Marshal.FreeBSTR(bstr);
            }
        }
        return string.Empty;
    }

    private static byte[] CopyPidlToBytes(IntPtr pidl)
    {
        uint size = ILGetSize(pidl);
        if (size == 0 || size > 65536) return [];
        byte[] bytes = new byte[size];
        Marshal.Copy(pidl, bytes, 0, (int)size);
        return bytes;
    }

    private static IntPtr AllocPidlFromBytes(byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0) return IntPtr.Zero;
        IntPtr ptr = Marshal.AllocCoTaskMem(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return ptr;
    }

    #region Shell COM Interop

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx; public int cy; }

    // x64 STRRET = uint uType (0..3) + 4B pad + union { LPWSTR pOleStr / UINT uOffset / char cStr[260] } = 272 bytes.
    [StructLayout(LayoutKind.Explicit, Size = 272)]
    private struct STRRET
    {
        [FieldOffset(0)] public uint uType;
        [FieldOffset(8)] public IntPtr pOleStr;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFO
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        public string? lpVerb;
        public string? lpFile;
        public string? lpParameters;
        public string? lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        public string? lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIcon;
        public IntPtr hProcess;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CMINVOKECOMMANDINFOEX
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        public IntPtr lpVerb;
        public IntPtr lpParameters;
        public IntPtr lpDirectory;
        public int nShow;
        public uint dwHotKey;
        public IntPtr hIcon;
        public IntPtr lpTitle;
        public IntPtr lpVerbW;
        public IntPtr lpParametersW;
        public IntPtr lpDirectoryW;
        public IntPtr lpTitleW;
        public POINT ptInvoke;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214E6-0000-0000-C000-000000000046")]
    private interface IShellFolder
    {
        [PreserveSig] int ParseDisplayName(IntPtr hwnd, IntPtr pbc, [MarshalAs(UnmanagedType.LPWStr)] string pszDisplayName, ref uint pchEaten, out IntPtr ppidl, ref uint pdwAttributes);
        [PreserveSig] int EnumObjects(IntPtr hwnd, uint grfFlags, out IEnumIDList? ppenumIDList);
        [PreserveSig] int BindToObject(IntPtr pidl, IntPtr pbc, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object? ppv);
        [PreserveSig] int BindToStorage(IntPtr pidl, IntPtr pbc, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object? ppv);
        [PreserveSig] int CompareIDs(IntPtr lParam, IntPtr pidl1, IntPtr pidl2);
        [PreserveSig] int CreateViewObject(IntPtr hwndOwner, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object? ppv);
        [PreserveSig] int GetAttributesOf(uint cidl, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] apidl, ref uint rgfInOut);
        [PreserveSig] int GetUIObjectOf(IntPtr hwndOwner, uint cidl, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] IntPtr[] apidl, ref Guid riid, IntPtr rgfReserved, [MarshalAs(UnmanagedType.Interface)] out object? ppv);
        [PreserveSig] int GetDisplayNameOf(IntPtr pidl, uint uFlags, out STRRET pName);
        [PreserveSig] int SetNameOf(IntPtr hwnd, IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string pszName, uint uFlags, out IntPtr ppidlOut);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F2-0000-0000-C000-000000000046")]
    private interface IEnumIDList
    {
        [PreserveSig] int Next(uint celt, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] rgelt, out uint pceltFetched);
        [PreserveSig] int Skip(uint celt);
        [PreserveSig] int Reset();
        [PreserveSig] int Clone(out IEnumIDList? ppenum);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214E4-0000-0000-C000-000000000046")]
    private interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
        [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, uint cchMax);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F4-0000-0000-C000-000000000046")]
    private interface IContextMenu2
    {
        [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
        [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, uint cchMax);
        [PreserveSig] int HandleMenuMsg(uint uMsg, IntPtr wParam, IntPtr lParam);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719")]
    private interface IContextMenu3
    {
        [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
        [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, uint cchMax);
        [PreserveSig] int HandleMenuMsg(uint uMsg, IntPtr wParam, IntPtr lParam);
        [PreserveSig] int HandleMenuMsg2(uint uMsg, IntPtr wParam, IntPtr lParam, out IntPtr plResult);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B")]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, uint flags, out IntPtr phbm);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("6D5140C1-7436-11CE-8034-00AA006009FA")]
    private interface IComServiceProvider
    {
        [PreserveSig] int QueryService(ref Guid guidService, ref Guid riid, out IntPtr ppvObject);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214E2-0000-0000-C000-000000000046")]
    private interface IShellBrowser
    {
        [PreserveSig] int GetWindow(out IntPtr phwnd);
        [PreserveSig] int ContextSensitiveHelp(bool fEnterMode);
        [PreserveSig] int InsertMenusSB(IntPtr hmenuShared, IntPtr lpMenuWidths);
        [PreserveSig] int SetMenuSB(IntPtr hmenuShared, IntPtr holemenuRes, IntPtr hwndActiveObject);
        [PreserveSig] int RemoveMenusSB(IntPtr hmenuShared);
        [PreserveSig] int SetStatusTextSB([MarshalAs(UnmanagedType.LPWStr)] string pszStatusText);
        [PreserveSig] int EnableModelessSB(bool fEnable);
        [PreserveSig] int TranslateAcceleratorSB(IntPtr pmsg, ushort wID);
        [PreserveSig] int BrowseObject(IntPtr pidl, uint wFlags);
        [PreserveSig] int GetViewStateStream(uint grfMode, out IntPtr ppStrm);
        [PreserveSig] int GetControlWindow(uint id, out IntPtr phwnd);
        [PreserveSig] int SendControlMsg(uint id, uint uMsg, IntPtr wParam, IntPtr lParam, out IntPtr pret);
        [PreserveSig] int QueryActiveShellView(out IntPtr ppshv);
        [PreserveSig] int OnViewWindowActive(IntPtr ppshv);
        [PreserveSig] int SetToolbarItems(IntPtr lpButtons, uint nButtons, uint uFlags);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE")]
    private interface IFolderView
    {
        [PreserveSig] int GetCurrentViewMode(out uint pViewMode);
        [PreserveSig] int SetCurrentViewMode(uint viewMode);
        [PreserveSig] int GetFolder(ref Guid riid, out IntPtr ppv);
        [PreserveSig] int Item(int iItemIndex, out IntPtr ppidl);
        [PreserveSig] int ItemCount(uint uFlags, out int pcItems);
        [PreserveSig] int Items(uint uFlags, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetSelectionMarkedItem(out int piItem);
        [PreserveSig] int GetFocusedItem(out int piItem);
        [PreserveSig] int GetItemPosition(IntPtr pidl, out POINT ppt);
        [PreserveSig] int GetSpacing(out POINT ppt);
        [PreserveSig] int GetDefaultSpacing(out POINT ppt);
        [PreserveSig] int GetAutoArrange();
        [PreserveSig] int SelectItem(int iItem, uint dwFlags);
        [PreserveSig] int SelectAndPositionItems(uint cidl, IntPtr apidl, IntPtr apt, uint dwFlags);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("1af3a467-214f-4298-908e-06b03e0b39f9")]
    private interface IFolderView2
    {
        [PreserveSig] int GetCurrentViewMode(out uint pViewMode);
        [PreserveSig] int SetCurrentViewMode(uint viewMode);
        [PreserveSig] int GetFolder(ref Guid riid, out IntPtr ppv);
        [PreserveSig] int Item(int iItemIndex, out IntPtr ppidl);
        [PreserveSig] int ItemCount(uint uFlags, out int pcItems);
        [PreserveSig] int Items(uint uFlags, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetSelectionMarkedItem(out int piItem);
        [PreserveSig] int GetFocusedItem(out int piItem);
        [PreserveSig] int GetItemPosition(IntPtr pidl, out POINT ppt);
        [PreserveSig] int GetSpacing(out POINT ppt);
        [PreserveSig] int GetDefaultSpacing(out POINT ppt);
        [PreserveSig] int GetAutoArrange();
        [PreserveSig] int SelectItem(int iItem, uint dwFlags);
        [PreserveSig] int SelectAndPositionItems(uint cidl, IntPtr apidl, IntPtr apt, uint dwFlags);
        [PreserveSig] int SetGroupBy(IntPtr key, bool fAscending);
        [PreserveSig] int GetGroupBy(IntPtr pkey, out bool pfAscending);
        [PreserveSig] int SetViewProperty(IntPtr pidl, IntPtr propkey, IntPtr propvar);
        [PreserveSig] int GetViewProperty(IntPtr pidl, IntPtr propkey, IntPtr ppropvar);
        [PreserveSig] int SetTileViewProperties(IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string pszPropList);
        [PreserveSig] int SetExtendedTileViewProperties(IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string pszPropList);
        [PreserveSig] int SetText(int iType, [MarshalAs(UnmanagedType.LPWStr)] string pwszText);
        [PreserveSig] int SetCurrentFolderFlags(uint dwMask, uint dwFlags);
        [PreserveSig] int GetCurrentFolderFlags(out uint pdwFlags);
        [PreserveSig] int GetSortColumnCount(out int pcColumns);
        [PreserveSig] int SetSortColumns(IntPtr rgSortColumns, int cColumns);
        [PreserveSig] int GetSortColumns(IntPtr rgSortColumns, int cColumns);
        [PreserveSig] int GetItem(int iItem, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetVisibleItem(int iStart, bool fPrevious, out int piItem);
        [PreserveSig] int GetSelectedItem(int iStart, out int piItem);
        [PreserveSig] int GetSelection(bool fNoneImpliesFolder, out IntPtr ppsia);
        [PreserveSig] int GetSelectionState(IntPtr pidl, out uint pdwFlags);
        [PreserveSig] int InvokeVerbOnSelection([MarshalAs(UnmanagedType.LPWStr)] string? pszVerb);
        [PreserveSig] int SetViewModeAndIconSize(int uViewMode, int iImageSize);
        [PreserveSig] int GetViewModeAndIconSize(out int puViewMode, out int piImageSize);
    }

    private const uint SPI_GETICONTITLELOGFONT = 0x001F;
    private const uint DTT_TEXTCOLOR = 1 << 0;
    private const uint DTT_SHADOWCOLOR = 1 << 2;
    private const uint DTT_SHADOWTYPE = 1 << 4;
    private const uint DTT_SHADOWOFFSET = 1 << 5;
    private const uint DTT_COMPOSITED = 1 << 13;
    private const int TST_CONTINUOUS = 2;
    private const uint DT_TOP = 0x00000000;
    private const uint DT_CENTER = 0x00000001;
    private const uint DT_WORDBREAK = 0x00000010;
    private const uint DT_NOPREFIX = 0x00000800;
    private const uint DT_EDITCONTROL = 0x00002000;
    private const uint DT_END_ELLIPSIS = 0x00008000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LOGFONTW
    {
        public int lfHeight;
        public int lfWidth;
        public int lfEscapement;
        public int lfOrientation;
        public int lfWeight;
        public byte lfItalic;
        public byte lfUnderline;
        public byte lfStrikeOut;
        public byte lfCharSet;
        public byte lfOutPrecision;
        public byte lfClipPrecision;
        public byte lfQuality;
        public byte lfPitchAndFamily;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string lfFaceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DTTOPTS
    {
        public int dwSize;
        public uint dwFlags;
        public uint crText;
        public uint crBorder;
        public uint crShadow;
        public int iTextShadowType;
        public POINT ptShadowOffset;
        public int iBorderSize;
        public int iFontPropId;
        public int iColorPropId;
        public int iStateId;
        [MarshalAs(UnmanagedType.Bool)] public bool fApplyOverlay;
        public int iGlowSize;
        public IntPtr pfnDrawTextCallback;
        public IntPtr lParam;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SystemParametersInfoForDpi(uint uiAction, uint uiParam, ref LOGFONTW pvParam, uint fWinIni, uint dpi);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFontIndirectW(ref LOGFONTW lplf);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenThemeData(IntPtr hwnd, string pszClassList);

    [DllImport("uxtheme.dll")]
    private static extern int CloseThemeData(IntPtr hTheme);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int DrawThemeTextEx(IntPtr hTheme, IntPtr hdc, int iPartId, int iStateId, string pszText, int cchText, uint dwTextFlags, ref Win32.RECT pRect, ref DTTOPTS pOptions);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private const uint SIID_LINK = 29;
    private const uint SHGSI_ICON = 0x000000100;
    private const uint SHGSI_LARGEICON = 0x000000000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHSTOCKICONINFO
    {
        public uint cbSize;
        public IntPtr hIcon;
        public int iSysImageIndex;
        public int iIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szPath;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetStockIconInfo(uint siid, uint uFlags, ref SHSTOCKICONINFO psii);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("shell32.dll")]
    private static extern int SHGetDesktopFolder(out IShellFolder? ppshf);

    [DllImport("shell32.dll")]
    private static extern uint ILGetSize(IntPtr pidl);

    [DllImport("shlwapi.dll")]
    private static extern int StrRetToBSTR(ref STRRET pstr, IntPtr pidl, out IntPtr pbstr);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO lpExecInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW lpFileOp);

    [DllImport("shell32.dll")]
    private static extern int SHDoDragDrop(IntPtr hwnd, IntPtr pdtobj, IntPtr pdsrc, uint dwEffect, out uint pdwEffect);

    [DllImport("shell32.dll")]
    private static extern int SHCreateItemFromIDList(IntPtr pidl, ref Guid riid, out IShellItemImageFactory? ppv);

    private const uint MF_STRING = 0x00000000;
    private const uint MF_POPUP = 0x00000010;
    private const uint MF_BYCOMMAND = 0x00000000;
    private const uint MF_BYPOSITION = 0x00000400;
    private const uint MF_SEPARATOR = 0x00000800;

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool InsertMenuW(IntPtr hMenu, uint uPosition, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool CheckMenuRadioItem(IntPtr hmenu, uint first, uint last, uint check, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hmenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    #endregion
}
