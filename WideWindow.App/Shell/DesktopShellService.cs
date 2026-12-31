using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using WideWindow.Diagnostics;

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
    /// IShellWindows(SWC_DESKTOP) -> IServiceProvider -> IShellBrowser -> IFolderView::Items / GetItemPosition.
    /// Avoids OpenProcess / VirtualAllocEx / ReadProcessMemory into explorer.exe completely (AV & anti-cheat safe!).
    /// </summary>
    public static List<FolderViewDesktopIcon>? ReadDesktopIconsViaFolderView()
    {
        object? swObj = null;
        object? dispObj = null;
        object? browserObj = null;
        object? viewObj = null;
        object? fvObj = null;
        object? folderObj = null;
        IEnumIDList? enumList = null;

        try
        {
            var swType = Type.GetTypeFromCLSID(CLSID_ShellWindows);
            if (swType == null) return null;
            swObj = Activator.CreateInstance(swType);
            if (swObj is not IShellWindows shellWindows) return null;

            object vtLoc = 0; // CSIDL_DESKTOP
            object vtEmpty = Type.Missing;
            dispObj = shellWindows.FindWindowSW(ref vtLoc, ref vtEmpty, SWC_DESKTOP, out _, SWFO_NEEDDISPATCH);
            if (dispObj is not IComServiceProvider sp) return null;

            Guid sid = SID_STopLevelBrowser;
            Guid iidSb = IID_IShellBrowser;
            if (sp.QueryService(ref sid, ref iidSb, out browserObj) != 0 || browserObj is not IShellBrowser sb)
                return null;

            if (sb.QueryActiveShellView(out viewObj) != 0 || viewObj == null)
                return null;

            if (viewObj is not IFolderView fv) return null;

            Guid iidSf = IID_IShellFolder;
            if (fv.GetFolder(ref iidSf, out folderObj) != 0 || folderObj is not IShellFolder desktopFolder)
                return null;

            if (fv.ItemCount(SVGIO_ALLVIEW, out int count) != 0 || count < 0) return null;
            var results = new List<FolderViewDesktopIcon>(Math.Max(16, count));

            Guid iidEnum = typeof(IEnumIDList).GUID;
            if (fv.Items(SVGIO_ALLVIEW, ref iidEnum, out object? enumObj) != 0 || enumObj is not IEnumIDList itemsEnum)
                return null;
            enumList = itemsEnum;

            IntPtr[] pidls = new IntPtr[1];
            while (enumList.Next(1, pidls, out uint fetched) == 0 && fetched == 1)
            {
                IntPtr pidl = pidls[0];
                if (pidl == IntPtr.Zero) continue;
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

                    string key = !string.IsNullOrEmpty(parsingName) ? parsingName : displayName;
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
            DebugLogger.Log("Shell", $"IFolderView COM reader unavailable ({ex.Message}), will fall back briefly.");
            return null;
        }
        finally
        {
            if (enumList != null) try { Marshal.ReleaseComObject(enumList); } catch { }
            if (folderObj != null && Marshal.IsComObject(folderObj)) try { Marshal.ReleaseComObject(folderObj); } catch { }
            if (fvObj != null && Marshal.IsComObject(fvObj)) try { Marshal.ReleaseComObject(fvObj); } catch { }
            if (viewObj != null && Marshal.IsComObject(viewObj)) try { Marshal.ReleaseComObject(viewObj); } catch { }
            if (browserObj != null && Marshal.IsComObject(browserObj)) try { Marshal.ReleaseComObject(browserObj); } catch { }
            if (dispObj != null && Marshal.IsComObject(dispObj)) try { Marshal.ReleaseComObject(dispObj); } catch { }
            if (swObj != null && Marshal.IsComObject(swObj)) try { Marshal.ReleaseComObject(swObj); } catch { }
        }
    }

    public static List<DesktopShellItem> EnumerateDesktopItems()
    {
        var results = new List<DesktopShellItem>(192);
        if (SHGetDesktopFolder(out IShellFolder? desktop) != 0 || desktop == null)
        {
            return results;
        }

        try
        {
            int hr = desktop.EnumObjects(IntPtr.Zero, SHCONTF_FOLDERS | SHCONTF_NONFOLDERS, out IEnumIDList? enumList);
            if (hr != 0 || enumList == null) return results;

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

                        string key = !string.IsNullOrEmpty(parsingName) ? parsingName : displayName;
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
        }
        finally
        {
            Marshal.ReleaseComObject(desktop);
        }

        return results;
    }

    public static bool OpenItem(DesktopShellItem item)
    {
        IntPtr pidl = AllocPidlFromBytes(item.PidlBytes);
        if (pidl == IntPtr.Zero) return false;

        try
        {
            var sei = new SHELLEXECUTEINFO
            {
                cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
                fMask = SEE_MASK_IDLIST,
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

        var pidls = new IntPtr[items.Count];
        try
        {
            for (int i = 0; i < items.Count; i++)
            {
                pidls[i] = AllocPidlFromBytes(items[i].PidlBytes);
            }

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
            foreach (var p in pidls)
            {
                if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p);
            }
            Marshal.ReleaseComObject(desktop);
        }
    }

    public static void ShowBackgroundContextMenu(
        IntPtr ownerHwnd,
        Point screenPt,
        Func<Func<int, IntPtr, IntPtr, (bool Handled, IntPtr Result)>, IDisposable> installMenuMsgHook)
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
                    installMenuMsgHook);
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

        var pidls = new IntPtr[items.Count];
        try
        {
            for (int i = 0; i < items.Count; i++) pidls[i] = AllocPidlFromBytes(items[i].PidlBytes);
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
            foreach (var p in pidls) if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p);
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

        var pidls = new IntPtr[items.Count];
        try
        {
            for (int i = 0; i < items.Count; i++) pidls[i] = AllocPidlFromBytes(items[i].PidlBytes);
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
            foreach (var p in pidls) if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p);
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
    /// Renders a high-DPI native Shell thumbnail/icon + Segoe UI drop-shadow label into premultiplied 32bpp BGRA
    /// for newly created or renamed files when PrintWindow capture isn't available.
    /// </summary>
    public static byte[]? RenderFallbackSpriteBgra(DesktopShellItem item, int width, int height, uint dpi)
    {
        if (width <= 16 || height <= 16) return null;

        IntPtr hBitmap = IntPtr.Zero;
        IntPtr pidl = AllocPidlFromBytes(item.PidlBytes);
        int iconSize = Math.Clamp((int)Math.Round(48.0 * dpi / 96.0), 32, 96);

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
                        // 0x00000000 = SIIGBF_RESIZETOFIT (uses real thumbnails for images/videos, icons for shortcuts!)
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

            using var canvas = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(canvas))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);

                int topPad = Math.Max(4, (int)Math.Round(6.0 * dpi / 96.0));
                if (hBitmap != IntPtr.Zero)
                {
                    using var iconBmp = HBitmapToAlphaBitmap(hBitmap);
                    if (iconBmp != null)
                    {
                        int drawW = Math.Min(iconSize, iconBmp.Width);
                        int drawH = Math.Min(iconSize, iconBmp.Height);
                        int ix = (width - drawW) / 2;
                        g.DrawImage(iconBmp, ix, topPad, drawW, drawH);
                    }
                }

                float fontPx = (float)(12.0 * dpi / 96.0);
                using var font = new Font("Segoe UI", fontPx, FontStyle.Regular, GraphicsUnit.Pixel);
                using var sf = new StringFormat
                {
                    Alignment = StringAlignment.Center,
                    LineAlignment = StringAlignment.Near,
                    Trimming = StringTrimming.EllipsisCharacter,
                    FormatFlags = StringFormatFlags.LineLimit
                };

                int textTop = topPad + iconSize + Math.Max(4, (int)Math.Round(5.0 * dpi / 96.0));
                var textRect = new RectangleF(4, textTop, width - 8, Math.Max(16, height - textTop - 2));

                // Soft dark shadow (matches Windows 11 desktop label shadow)
                using var shadowBrush = new SolidBrush(Color.FromArgb(195, 0, 0, 0));
                g.DrawString(item.DisplayName, font, shadowBrush, new RectangleF(textRect.X + 1, textRect.Y + 1, textRect.Width, textRect.Height), sf);
                g.DrawString(item.DisplayName, font, shadowBrush, new RectangleF(textRect.X, textRect.Y + 1.5f, textRect.Width, textRect.Height), sf);

                using var textBrush = new SolidBrush(Color.White);
                g.DrawString(item.DisplayName, font, textBrush, textRect, sf);
            }

            var bits = canvas.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                byte[] buffer = new byte[width * height * 4];
                int rowBytes = width * 4;
                for (int y = 0; y < height; y++)
                {
                    Marshal.Copy(IntPtr.Add(bits.Scan0, y * bits.Stride), buffer, y * rowBytes, rowBytes);
                }
                return buffer;
            }
            finally
            {
                canvas.UnlockBits(bits);
            }
        }
        catch (Exception ex)
        {
            DebugLogger.Log("Shell", $"RenderFallbackSpriteBgra('{item.DisplayName}') failed: {ex.Message}");
            return null;
        }
        finally
        {
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (pidl != IntPtr.Zero) Marshal.FreeCoTaskMem(pidl);
        }
    }

    private static void TrackAndInvokeContextMenu(
        IntPtr ownerHwnd,
        IContextMenu cm,
        Point screenPt,
        uint queryFlags,
        string? workingDir,
        Action? interceptRename,
        Func<Func<int, IntPtr, IntPtr, (bool Handled, IntPtr Result)>, IDisposable> installMenuMsgHook)
    {
        IntPtr hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero) return;

        IContextMenu2? cm2 = cm as IContextMenu2;
        IContextMenu3? cm3 = cm as IContextMenu3;

        try
        {
            cm.QueryContextMenu(hMenu, 0, 1, 0x7FFF, queryFlags);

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

    [StructLayout(LayoutKind.Explicit, Size = 264)]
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

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsDual), Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85")]
    private interface IShellWindows
    {
        int Count { get; }
        [return: MarshalAs(UnmanagedType.IDispatch)] object Item(object index);
        [return: MarshalAs(UnmanagedType.IUnknown)] object _NewEnum();
        void Register([MarshalAs(UnmanagedType.IDispatch)] object pid, int hwnd, int swClass, out int plCookie);
        void RegisterPending(int lThreadId, ref object pvarloc, ref object pvarlocRoot, int swClass, out int plCookie);
        void Revoke(int lCookie);
        void OnNavigate(int lCookie, ref object pvarloc);
        void OnActivated(int lCookie, bool fActive);
        [return: MarshalAs(UnmanagedType.IDispatch)]
        object? FindWindowSW(ref object pvarloc, ref object pvarlocRoot, int swClass, out int pHWND, int swfwOptions);
        void OnCreated(int lCookie, [MarshalAs(UnmanagedType.IUnknown)] object punk);
        void ProcessAttachDetach(bool fAttach);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("6D5140C1-7436-11CE-8034-00AA006009FA")]
    private interface IComServiceProvider
    {
        [PreserveSig] int QueryService(ref Guid guidService, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppvObject);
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
        [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.IUnknown)] out object? ppshv);
        [PreserveSig] int OnViewWindowActive([MarshalAs(UnmanagedType.IUnknown)] object ppshv);
        [PreserveSig] int SetToolbarItems(IntPtr lpButtons, uint nButtons, uint uFlags);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE")]
    private interface IFolderView
    {
        [PreserveSig] int GetCurrentViewMode(out uint pViewMode);
        [PreserveSig] int SetCurrentViewMode(uint viewMode);
        [PreserveSig] int GetFolder(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);
        [PreserveSig] int Item(int iItemIndex, out IntPtr ppidl);
        [PreserveSig] int ItemCount(uint uFlags, out int pcItems);
        [PreserveSig] int Items(uint uFlags, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);
        [PreserveSig] int GetSelectionMarkedItem(out int piItem);
        [PreserveSig] int GetFocusedItem(out int piItem);
        [PreserveSig] int GetItemPosition(IntPtr pidl, out POINT ppt);
        [PreserveSig] int GetSpacing(out POINT ppt);
        [PreserveSig] int GetDefaultSpacing(out POINT ppt);
        [PreserveSig] int GetAutoArrange();
        [PreserveSig] int SelectItem(int iItem, uint dwFlags);
        [PreserveSig] int SelectAndPositionItems(uint cidl, IntPtr apidl, IntPtr apt, uint dwFlags);
    }

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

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

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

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
