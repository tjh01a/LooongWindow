using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using WideWindow.Core;
using WideWindow.Diagnostics;
using WideWindow.Interop;
using WideWindow.Shell;

namespace WideWindow.Desktop;

public enum DesktopPhase
{
    Native = 0,
    CanvasActive = 1
}

/// <summary>
/// Route A Desktop Icon Controller:
/// - Captures 100% native Win11 pixel sprites from PrintWindow(SHELLDLL_DefView, 0) once at startup.
/// - Never writes LVM_SETITEMPOSITION32, never modifies Explorer SnapToGrid/FFlags, never fights CDefView.
/// - Hosts all desktop interactions on the 320Hz DirectComposition canvas with 0 flicker, 0 icon scrambling,
///   edge-scroll cross-screen dragging, native Shell COM context menus (IContextMenu3), native OLE drag-out
///   (SHDoDragDrop), external drop-in (WM_DROPFILES), F2 inline rename, Delete to Recycle Bin, and FileSystemWatcher sync.
/// - Exiting or pausing immediately reveals the completely untouched native Windows desktop.
/// </summary>
public sealed class DesktopIconDriver : IDisposable
{
    private const int TextBufferChars = 260;
    private const int EdgeScrollZonePx = 48;

    private enum PointerMode
    {
        None = 0,
        PendingIconDrag = 1,
        DraggingIcons = 2,
        Marquee = 3
    }

    private sealed class TrackedIcon
    {
        public string Key { get; set; } = string.Empty;
        public DesktopShellItem? ShellItem { get; set; }
        public string DisplayName { get; set; } = string.Empty;
        public int OriginalX { get; set; }
        public int OriginalY { get; set; }
        public double VirtualX { get; set; }
        public int VirtualY { get; set; }
        public int ItemBoundsOffsetX { get; set; } = -5;
        public int ItemBoundsOffsetY { get; set; } = 3;
        public int BoundsWidth { get; set; } = 111;
        public int BoundsHeight { get; set; } = 148;
    }

    // Win11 Fluent translucent colors (premultiplied RGBA)
    private static readonly Vector4 HoverFill = Premult(1f, 1f, 1f, 0.13f);
    private static readonly Vector4 HoverBorder = Premult(1f, 1f, 1f, 0.28f);
    private static readonly Vector4 SelectedFill = Premult(0.45f, 0.78f, 1f, 0.26f);
    private static readonly Vector4 SelectedBorder = Premult(0.58f, 0.85f, 1f, 0.65f);
    private static readonly Vector4 DropTargetFill = Premult(0.35f, 0.85f, 0.55f, 0.28f);
    private static readonly Vector4 DropTargetBorder = Premult(0.45f, 0.95f, 0.65f, 0.75f);
    private static readonly Vector4 MarqueeFill = Premult(0.0f, 0.47f, 0.84f, 0.22f);
    private static readonly Vector4 MarqueeBorder = Premult(0.20f, 0.65f, 1.0f, 0.85f);

    private readonly object _stateLock = new();
    private readonly object _nativeOpLock = new();
    private readonly object _renderFrameLock = new();
    private readonly VirtualSpaceEngine _engine;
    private readonly AppSettings _settings;
    private readonly DesktopGpuRenderer? _gpu;
    private readonly SynchronizationContext? _uiSyncContext;

    private DesktopHandles _handles;
    private IntPtr _explorerProcess;
    private IntPtr _remoteMem;
    private IntPtr _remoteLvItemPtr;
    private IntPtr _remoteTextPtr;
    private int _iconSpacingX = 111;
    private int _iconSpacingY = 166;
    private int _gridOriginX = 5;
    private int _gridOriginY = 2;
    private int _medianBoundsOffsetX = -5;
    private int _medianBoundsOffsetY = 3;
    private int _medianBoundsWidth = 111;
    private int _medianBoundsHeight = 148;

    private readonly List<TrackedIcon> _icons = new();
    private readonly Dictionary<string, TrackedIcon> _iconsByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _ignoredHiddenShellKeys = new(StringComparer.OrdinalIgnoreCase);

    // Reusable render buffers (zero GC per frame)
    private readonly List<DesktopGpuRenderer.SpriteDrawItem> _drawItemsBuffer = new(256);
    private readonly List<DesktopGpuRenderer.SpriteDrawItem> _dragGhostBuffer = new(64);
    private readonly List<DesktopGpuRenderer.UiBoxItem> _backdropBoxesBuffer = new(64);

    // Canvas interaction state (accessed on UI thread; snapshotted under _stateLock for RenderLoop)
    private readonly HashSet<string> _selectedKeys = new(StringComparer.OrdinalIgnoreCase);
    private string? _hoveredKey;
    private string? _dropTargetKey;
    private PointerMode _pointerMode = PointerMode.None;
    private Point _pressPt;
    private Point _currentPt;
    private double _dragStartViewportX;
    private bool _oleDragActive;
    private long _externalHoverStartTick;
    private int _cxDrag;
    private int _cyDrag;
    private readonly System.Windows.Forms.Timer _edgeScrollTimer;

    // Inline F2 rename overlay form
    private Form? _renameForm;
    private Font? _renameFont;

    // Real-time desktop filesystem watchers (User Desktop + Public Desktop) + dedicated STA sync thread
    private FileSystemWatcher? _userDesktopWatcher;
    private FileSystemWatcher? _publicDesktopWatcher;
    private readonly System.Threading.Timer _fsSyncDebounceTimer;
    private readonly AutoResetEvent _fsSyncWake = new(false);
    private readonly Thread _fsSyncThread;
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string OldPath, string NewPath)> _pendingRenames = new();
    private Point? _pendingExternalDropVirtualPt;
    private long _pendingDropExpireTick;

    private volatile DesktopPhase _phase = DesktopPhase.Native;
    private double _lastViewportX;
    private bool _hasInitialized;
    private volatile bool _disposed;
    private double _emaFrameMs;

    public DesktopHandles Handles => _handles;
    public int IconCount { get { lock (_stateLock) return _icons.Count; } }
    public DesktopPhase Phase => _phase;
    public bool IsEngagedOrHandingOff => _phase == DesktopPhase.CanvasActive;
    public DesktopGpuRenderer? GpuRenderer => _gpu;

    public DesktopIconDriver(
        DesktopHandles handles,
        VirtualSpaceEngine engine,
        AppSettings settings,
        DesktopGpuRenderer? gpuRenderer)
    {
        _handles = handles;
        _engine = engine;
        _settings = settings;
        _gpu = gpuRenderer;
        _uiSyncContext = SynchronizationContext.Current;
        _cxDrag = Math.Max(4, Win32.GetSystemMetrics(Win32.SM_CXDRAG));
        _cyDrag = Math.Max(4, Win32.GetSystemMetrics(Win32.SM_CYDRAG));

        _fsSyncDebounceTimer = new System.Threading.Timer(_ => SignalFsSync(), null, Timeout.Infinite, Timeout.Infinite);
        _fsSyncThread = new Thread(FsSyncStaLoop)
        {
            Name = "LooongWindow.ShellSyncSTA",
            IsBackground = true
        };
        _fsSyncThread.SetApartmentState(ApartmentState.STA);
        _fsSyncThread.Start();

        _edgeScrollTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _edgeScrollTimer.Tick += OnEdgeScrollTick;

        if (_gpu != null)
        {
            _gpu.UpdateProgmanHandle(handles.Progman);
            _gpu.CanvasMouseDown += OnCanvasMouseDown;
            _gpu.CanvasMouseMove += OnCanvasMouseMove;
            _gpu.CanvasMouseUp += OnCanvasMouseUp;
            _gpu.CanvasMouseDoubleClick += OnCanvasDoubleClick;
            _gpu.CanvasMouseWheel += OnCanvasMouseWheel;
            _gpu.CanvasKeyDown += OnCanvasKeyDown;
            _gpu.CanvasCaptureLost += OnCanvasCaptureLost;
            _gpu.CanvasFilesDropped += OnCanvasFilesDropped;
            _gpu.DeviceRecovered += () => ForceRecaptureNativeLayer();
        }

        _handles = handles;
        ReadIconSpacing();
    }

    private void SignalFsSync()
    {
        if (_disposed) return;
        try { _fsSyncWake.Set(); } catch (ObjectDisposedException) { }
    }

    private void FsSyncStaLoop()
    {
        while (!_disposed)
        {
            try
            {
                _fsSyncWake.WaitOne();
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            if (_disposed) break;
            try
            {
                SyncShellItemsFromDisk();
            }
            catch (Exception ex)
            {
                DebugLogger.Log("Sync", $"STA sync error: {ex.Message}");
            }
        }
    }

    private static Vector4 Premult(float r, float g, float b, float a) => new(r * a, g * a, b * a, a);

    private void AttachToExplorer(DesktopHandles handles)
    {
        ReleaseExplorerResources();

        _handles = handles;
        _gpu?.UpdateProgmanHandle(handles.Progman);
        _explorerProcess = Win32.OpenProcess(
            Win32.PROCESS_VM_OPERATION | Win32.PROCESS_VM_READ | Win32.PROCESS_VM_WRITE,
            false,
            handles.ExplorerPid);

        if (_explorerProcess == IntPtr.Zero)
        {
            throw new InvalidOperationException($"Failed to open explorer.exe (PID {handles.ExplorerPid}), Win32 error {Marshal.GetLastWin32Error()}.");
        }

        const int totalBytes = 64 + 128 + (TextBufferChars * 2);
        _remoteMem = Win32.VirtualAllocEx(
            _explorerProcess,
            IntPtr.Zero,
            (UIntPtr)totalBytes,
            Win32.MEM_COMMIT | Win32.MEM_RESERVE,
            Win32.PAGE_READWRITE);

        if (_remoteMem == IntPtr.Zero)
        {
            ReleaseExplorerResources();
            throw new InvalidOperationException($"VirtualAllocEx failed with Win32 error {Marshal.GetLastWin32Error()}.");
        }

        _remoteLvItemPtr = IntPtr.Add(_remoteMem, 64);
        _remoteTextPtr = IntPtr.Add(_remoteLvItemPtr, 128);
    }

    private void ReadIconSpacing()
    {
        long spacing = Win32.SendMessage(_handles.ListView, Win32.LVM_GETITEMSPACING, IntPtr.Zero, IntPtr.Zero).ToInt64();
        int dx = (int)(spacing & 0xFFFF);
        int dy = (int)((spacing >> 16) & 0xFFFF);
        if (dx > 20 && dx < 600) _iconSpacingX = dx;
        if (dy > 20 && dy < 600) _iconSpacingY = dy;
    }

    public bool EnsureAttached()
    {
        lock (_nativeOpLock)
        {
            if (_disposed) return false;
            if (Win32.IsWindow(_handles.ListView))
            {
                Win32.GetWindowThreadProcessId(_handles.ListView, out uint currentPid);
                if (currentPid == _handles.ExplorerPid)
                {
                    return true;
                }
            }

            return RefreshDisplayMetrics();
        }
    }

    /// <summary>
    /// Always re-queries display geometry, DPI, refresh rate, taskbar work area, and icon spacing
    /// (never short-circuits on unchanged explorer.exe PID!). Fixes P0-6 display/DPI hot-switch bug.
    /// </summary>
    public bool RefreshDisplayMetrics()
    {
        lock (_nativeOpLock)
        {
            if (_disposed) return false;
            var fresh = DesktopWindowFinder.FindDesktop();
            if (fresh == null) return false;

            bool changed =
                fresh.ScreenWidth != _handles.ScreenWidth ||
                fresh.ScreenHeight != _handles.ScreenHeight ||
                fresh.MonitorLeft != _handles.MonitorLeft ||
                fresh.MonitorTop != _handles.MonitorTop ||
                fresh.WorkWidth != _handles.WorkWidth ||
                fresh.WorkHeight != _handles.WorkHeight ||
                fresh.Dpi != _handles.Dpi ||
                fresh.RefreshRateHz != _handles.RefreshRateHz ||
                fresh.ListView != _handles.ListView;

            _handles = fresh;
            _gpu?.UpdateProgmanHandle(fresh.Progman);
            ReadIconSpacing();
            _cxDrag = Math.Max(4, Win32.GetSystemMetrics(Win32.SM_CXDRAG));
            _cyDrag = Math.Max(4, Win32.GetSystemMetrics(Win32.SM_CYDRAG));

            if (changed)
            {
                _gpu?.Resize(fresh.ScreenWidth, fresh.ScreenHeight, fresh.MonitorLeft, fresh.MonitorTop);
                _engine.UpdateScreenWidth(fresh.ScreenWidth, fresh.RefreshRateHz);
                DebugLogger.Log("Driver",
                    $"Display metrics updated: {fresh.ScreenWidth}x{fresh.ScreenHeight}@{fresh.RefreshRateHz}Hz DPI={fresh.Dpi} origin=({fresh.MonitorLeft},{fresh.MonitorTop}) work={fresh.WorkWidth}x{fresh.WorkHeight}");
            }
            return true;
        }
    }

    public void NotifyWheelActivity(int wheelDelta)
    {
        if (_disposed || !_settings.Enabled) return;
        _engine.AddWheelImpulse(wheelDelta);
    }

    public void NotifyScrollToRequested(double normalizedTargetX)
    {
        if (_disposed) return;
        _engine.ScrollTo(normalizedTargetX);
    }

    public void MarkNativeContentDirty(string reason)
    {
        if (_disposed || !_hasInitialized) return;
        _fsSyncDebounceTimer.Change(150, Timeout.Infinite);
    }

    public bool InitializeOnStartup(out bool recoveredFromCrash)
    {
        recoveredFromCrash = false;

        lock (_nativeOpLock)
        {
            if (!EnsureAttached()) return false;

            // Always ensure native DefView/ListView are visible before initial sprite capture
            Win32.SetLayeredWindowAttributes(_handles.DefView, 0, 255, Win32.LWA_ALPHA);
            Win32.ShowWindow(_handles.DefView, Win32.SW_SHOWNA);
            Win32.ShowWindow(_handles.ListView, Win32.SW_SHOWNA);
            Win32.DwmFlush();

            if (StatePersistence.HasUncleanShutdownLock())
            {
                recoveredFromCrash = true;
                StatePersistence.ReleaseRunLock();
            }

            // 1. Read real desktop icon positions via ZERO-INJECTION official IFolderView COM first!
            //    (Falls back briefly to OpenProcess/VirtualAllocEx only if COM is unavailable, releasing immediately!)
            var rawIcons = ReadDesktopIconsZeroInjectionOrFallback(includeBounds: true);
            if (rawIcons.Count > 0)
            {
                _gridOriginX = rawIcons.Min(r => Math.Max(0, r.X % _iconSpacingX));
                _gridOriginY = rawIcons.Min(r => Math.Max(0, r.Y % _iconSpacingY));
                if (_gridOriginX > 40) _gridOriginX = 5;
                if (_gridOriginY > 40) _gridOriginY = 2;

                var withBounds = rawIcons.Where(r => r.HasBounds).ToList();
                if (withBounds.Count > 0)
                {
                    _medianBoundsOffsetX = withBounds.Select(r => r.BoundsLeft - r.X).OrderBy(v => v).ElementAt(withBounds.Count / 2);
                    _medianBoundsOffsetY = withBounds.Select(r => r.BoundsTop - r.Y).OrderBy(v => v).ElementAt(withBounds.Count / 2);
                    _medianBoundsWidth = withBounds.Select(r => r.BoundsRight - r.BoundsLeft).OrderBy(v => v).ElementAt(withBounds.Count / 2);
                    _medianBoundsHeight = withBounds.Select(r => r.BoundsBottom - r.BoundsTop).OrderBy(v => v).ElementAt(withBounds.Count / 2);
                }
            }

            // 2. Enumerate real Shell namespace items (PIDLs, full paths, Recycle Bin, etc.)
            var shellItems = DesktopShellService.EnumerateDesktopItems();
            var shellByDisplay = new Dictionary<string, Queue<DesktopShellItem>>(StringComparer.OrdinalIgnoreCase);
            foreach (var si in shellItems)
            {
                if (!shellByDisplay.TryGetValue(si.DisplayName, out var q))
                {
                    q = new Queue<DesktopShellItem>();
                    shellByDisplay[si.DisplayName] = q;
                }
                q.Enqueue(si);
            }

            // 3. Load saved virtual layout (if user previously arranged icons across 3W)
            var savedVirtual = StatePersistence.LoadVirtualLayout();
            var savedMap = new Dictionary<string, SavedVirtualIconPoint>(StringComparer.OrdinalIgnoreCase);
            if (savedVirtual != null)
            {
                foreach (var s in savedVirtual.Icons) savedMap[s.Key] = s;
            }

            var nativeSnapshot = new NativeDesktopSnapshot
            {
                CapturedAtUtc = DateTime.UtcNow,
                ScreenWidth = _handles.ScreenWidth,
                ScreenHeight = _handles.ScreenHeight
            };

            var newList = new List<TrackedIcon>(rawIcons.Count);
            var captureItems = new List<DesktopGpuRenderer.IconCaptureItem>(rawIcons.Count);
            var usedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var raw in rawIcons)
            {
                DesktopShellItem? matchedShell = null;
                if (shellByDisplay.TryGetValue(raw.DisplayName, out var q) && q.Count > 0)
                {
                    matchedShell = q.Dequeue();
                }

                string key = matchedShell?.Key ?? raw.Key;
                if (!usedKeys.Add(key))
                {
                    key = raw.Key;
                    usedKeys.Add(key);
                }

                int safeX = ClampToVisibleX(raw.X);
                int safeY = ClampToVisibleY(raw.Y);

                nativeSnapshot.Icons.Add(new SavedIconPoint { Key = raw.Key, X = safeX, Y = safeY });

                double vx = raw.X;
                int vy = raw.Y;
                if (savedMap.TryGetValue(key, out var sv) || savedMap.TryGetValue(raw.Key, out sv))
                {
                    vx = sv.VirtualX;
                    vy = ClampToVisibleY(sv.VirtualY);
                }

                int bOffX = raw.HasBounds ? raw.BoundsLeft - raw.X : _medianBoundsOffsetX;
                int bOffY = raw.HasBounds ? raw.BoundsTop - raw.Y : _medianBoundsOffsetY;
                int bW = raw.HasBounds ? raw.BoundsRight - raw.BoundsLeft : _medianBoundsWidth;
                int bH = raw.HasBounds ? raw.BoundsBottom - raw.BoundsTop : _medianBoundsHeight;

                var tracked = new TrackedIcon
                {
                    Key = key,
                    ShellItem = matchedShell,
                    DisplayName = raw.DisplayName,
                    OriginalX = safeX,
                    OriginalY = safeY,
                    VirtualX = vx,
                    VirtualY = vy,
                    ItemBoundsOffsetX = bOffX,
                    ItemBoundsOffsetY = bOffY,
                    BoundsWidth = bW,
                    BoundsHeight = bH
                };
                newList.Add(tracked);

                if (raw.HasBounds)
                {
                    captureItems.Add(new DesktopGpuRenderer.IconCaptureItem(key, raw.BoundsLeft, raw.BoundsTop, raw.BoundsRight, raw.BoundsBottom));
                }
            }

            lock (_stateLock)
            {
                _icons.Clear();
                _iconsByKey.Clear();
                _ignoredHiddenShellKeys.Clear();
                foreach (var ic in newList)
                {
                    _icons.Add(ic);
                    _iconsByKey[ic.Key] = ic;
                }
                // Record hidden Shell namespace roots (e.g. '此电脑', '控制面板', '库') not shown on user's real desktop
                foreach (var si in shellItems)
                {
                    if (!_iconsByKey.ContainsKey(si.Key))
                    {
                        _ignoredHiddenShellKeys.Add(si.Key);
                    }
                }
                _lastViewportX = 0;
                _hasInitialized = true;
            }

            // Preserve permanent backup if missing
            StatePersistence.SaveOriginalBackupIfMissing(nativeSnapshot);
            StatePersistence.AcquireRunLock();

            // 4. Capture 100% genuine Win11 native pixel sprites while DefView is still visible!
            if (_gpu != null)
            {
                int cropOffX = _handles.MonitorLeft - _handles.DefViewLeft;
                int cropOffY = _handles.MonitorTop - _handles.DefViewTop;
                _gpu.CaptureNativeDesktopLayer(
                    _handles.DefView,
                    0,
                    captureItems,
                    isNativeDesktopVisible: true,
                    defViewWidth: _handles.DefViewWidth,
                    defViewHeight: _handles.DefViewHeight,
                    cropOffsetX: cropOffX,
                    cropOffsetY: cropOffY);

                // Ensure any item not captured by PrintWindow gets a crisp high-DPI Shell fallback sprite
                foreach (var ic in newList)
                {
                    if (!_gpu.TryGetSprite(ic.Key, out _) && ic.ShellItem != null)
                    {
                        byte[]? bgra = DesktopShellService.RenderFallbackSpriteBgra(ic.ShellItem, ic.BoundsWidth, ic.BoundsHeight, _handles.Dpi);
                        if (bgra != null)
                        {
                            _gpu.UploadSpriteBgra(ic.Key, bgra, ic.BoundsWidth, ic.BoundsHeight);
                        }
                    }
                }
            }

            // 5. Activate interactive 320Hz canvas seamlessly (zero flash!)
            if (_settings.Enabled && _gpu != null)
            {
                ActivateCanvasLocked();
            }

            StartDesktopWatchers();

            DebugLogger.Telemetry.ActiveEngine = "RouteA_NativeSpriteCanvas";
            DebugLogger.Telemetry.Phase = _phase.ToString();
            DebugLogger.Log("Startup",
                $"Ready [Route A]: icons={newList.Count}, shellMatched={newList.Count(i => i.ShellItem != null)}, sprites={_gpu?.CachedSpriteCount ?? 0}, screen={_handles.ScreenWidth}x{_handles.ScreenHeight}@{_handles.RefreshRateHz}Hz, dpi={_handles.Dpi}");

            return true;
        }
    }

    private void ActivateCanvasLocked()
    {
        if (_gpu == null) return;

        // Show canvas FIRST -> render & flush -> THEN hide native DefView (0-frame flash!)
        _gpu.ShowOverlay(_handles.Progman);
        RenderCurrentFrameInternal(_lastViewportX);
        Win32.DwmFlush();

        Win32.SetLayeredWindowAttributes(_handles.DefView, 0, 0, Win32.LWA_ALPHA);
        Win32.ShowWindow(_handles.DefView, Win32.SW_HIDE);

        _phase = DesktopPhase.CanvasActive;
        DebugLogger.Telemetry.Phase = _phase.ToString();
        DebugLogger.Log("Canvas", $"Activated {_handles.RefreshRateHz}Hz interactive canvas ({_gpu.LastZOrderInfo})");
    }

    private void DeactivateCanvasLocked()
    {
        Win32.SetLayeredWindowAttributes(_handles.DefView, 0, 255, Win32.LWA_ALPHA);
        Win32.ShowWindow(_handles.ListView, Win32.SW_SHOWNA);
        Win32.ShowWindow(_handles.DefView, Win32.SW_SHOWNA);
        Win32.RedrawWindow(_handles.DefView, IntPtr.Zero, IntPtr.Zero,
            Win32.RDW_INVALIDATE | Win32.RDW_ERASE | Win32.RDW_ALLCHILDREN | Win32.RDW_UPDATENOW);
        Win32.DwmFlush();

        _gpu?.HideOverlay();
        _phase = DesktopPhase.Native;
        DebugLogger.Telemetry.Phase = _phase.ToString();
    }

    public void ApplyViewport(double viewportX)
    {
        if (_disposed || !_hasInitialized || _gpu == null || _phase != DesktopPhase.CanvasActive) return;

        var sw = Stopwatch.StartNew();
        lock (_stateLock) _lastViewportX = viewportX;
        RenderCurrentFrameInternal(viewportX);
        sw.Stop();
        DebugLogger.Telemetry.LastIconWorkMs = sw.Elapsed.TotalMilliseconds;
        UpdateTelemetry(viewportX, sw.Elapsed.TotalMilliseconds, _gpu.LastDrawQuadCount);
    }

    public void OnAnimationSettled(double viewportX)
    {
        lock (_stateLock) _lastViewportX = viewportX;
        if (_phase == DesktopPhase.CanvasActive)
        {
            RenderCurrentFrameInternal(viewportX);
        }
    }

    public void RefreshCurrentFrame()
    {
        if (_disposed || !_hasInitialized || _gpu == null || _phase != DesktopPhase.CanvasActive) return;
        RenderCurrentFrameInternal(_engine.CurrentViewportX);
    }

    public void ForceRecaptureNativeLayer()
    {
        if (_disposed || _gpu == null) return;
        RunOnUiThread(() =>
        {
            lock (_nativeOpLock)
            {
                if (!EnsureAttached()) return;
                bool wasActive = _phase == DesktopPhase.CanvasActive;
                if (wasActive)
                {
                    Win32.SetLayeredWindowAttributes(_handles.DefView, 0, 255, Win32.LWA_ALPHA);
                    Win32.ShowWindow(_handles.DefView, Win32.SW_SHOWNA);
                    Win32.ShowWindow(_handles.ListView, Win32.SW_SHOWNA);
                    Win32.RedrawWindow(_handles.ListView, IntPtr.Zero, IntPtr.Zero,
                        Win32.RDW_INVALIDATE | Win32.RDW_ERASE | Win32.RDW_ALLCHILDREN | Win32.RDW_UPDATENOW);
                    Win32.DwmFlush();
                }

                var rawIcons = ReadDesktopIconsZeroInjectionOrFallback(includeBounds: true);
                var captureItems = new List<DesktopGpuRenderer.IconCaptureItem>(rawIcons.Count);
                lock (_stateLock)
                {
                    var keyQueueByName = new Dictionary<string, Queue<string>>(StringComparer.OrdinalIgnoreCase);
                    foreach (var x in _icons)
                    {
                        if (!keyQueueByName.TryGetValue(x.DisplayName, out var q))
                        {
                            q = new Queue<string>();
                            keyQueueByName[x.DisplayName] = q;
                        }
                        q.Enqueue(x.Key);
                    }
                    foreach (var raw in rawIcons)
                    {
                        if (!raw.HasBounds) continue;
                        if (keyQueueByName.TryGetValue(raw.DisplayName, out var q) && q.Count > 0)
                        {
                            string key = q.Dequeue();
                            captureItems.Add(new DesktopGpuRenderer.IconCaptureItem(key, raw.BoundsLeft, raw.BoundsTop, raw.BoundsRight, raw.BoundsBottom));
                        }
                    }
                }
                int cropOffX = _handles.MonitorLeft - _handles.DefViewLeft;
                int cropOffY = _handles.MonitorTop - _handles.DefViewTop;
                _gpu.CaptureNativeDesktopLayer(
                    _handles.DefView,
                    0,
                    captureItems,
                    isNativeDesktopVisible: true,
                    defViewWidth: _handles.DefViewWidth,
                    defViewHeight: _handles.DefViewHeight,
                    cropOffsetX: cropOffX,
                    cropOffsetY: cropOffY);

                if (wasActive)
                {
                    Win32.SetLayeredWindowAttributes(_handles.DefView, 0, 0, Win32.LWA_ALPHA);
                    Win32.ShowWindow(_handles.DefView, Win32.SW_HIDE);
                    RenderCurrentFrameInternal(_lastViewportX);
                }
            }
        });
    }

    public void ResetVirtualLayoutToNative()
    {
        lock (_stateLock)
        {
            foreach (var ic in _icons)
            {
                ic.VirtualX = ic.OriginalX;
                ic.VirtualY = ic.OriginalY;
            }
            _selectedKeys.Clear();
        }

        try
        {
            string vpath = Path.Combine(AppSettings.DataDirectory, "virtual_layout.json");
            if (File.Exists(vpath)) File.Delete(vpath);
        }
        catch { }

        _engine.SnapToOrigin();
        lock (_stateLock) _lastViewportX = 0;
        RenderCurrentFrameInternal(0);
        DebugLogger.Log("Layout", "Reset virtual icon layout back to native positions.");
    }

    public void SyncFromDesktopIfIdle(bool checkFingerprint = false)
    {
        // Route A uses event-driven FileSystemWatcher — zero periodic polling needed!
    }

    public void PauseToNativeLayout()
    {
        lock (_nativeOpLock)
        {
            if (_disposed || !EnsureAttached()) return;
            CloseRenameBox();
            SaveVirtualLayoutSnapshot();
            DeactivateCanvasLocked();
            DebugLogger.Log("Driver", "Paused -> native desktop restored instantly (0 modifications).");
        }
    }

    public void ResumeFromPause()
    {
        lock (_nativeOpLock)
        {
            if (_disposed || !EnsureAttached() || _gpu == null) return;
            ActivateCanvasLocked();
            DebugLogger.Log("Driver", "Resumed Route A interactive canvas.");
        }
    }

    public void RestoreNativeLayout()
    {
        lock (_nativeOpLock)
        {
            if (_disposed) return;
            try
            {
                CloseRenameBox();
                SaveVirtualLayoutSnapshot();
                if (EnsureAttached())
                {
                    DeactivateCanvasLocked();
                }
                DebugLogger.Log("Driver", "Exited cleanly -> native desktop 100% untouched.");
            }
            finally
            {
                StatePersistence.ReleaseRunLock();
            }
        }
    }

    public bool RestoreFromPermanentBackup()
    {
        // In Route A, real desktop is never altered; resetting virtual layout + restoring native view suffices.
        ResetVirtualLayoutToNative();
        lock (_nativeOpLock)
        {
            if (EnsureAttached())
            {
                DeactivateCanvasLocked();
            }
        }
        return true;
    }

    public void EnterSafeModeToOrigin(string reason)
    {
        if (_disposed) return;
        DebugLogger.Log("SafeMode", $"Event ({reason}) -> refreshing display metrics & canvas.");
        _engine.StopImmediately();
        _engine.SnapToOrigin();
        lock (_stateLock) _lastViewportX = 0;
        RefreshDisplayMetrics();
        if (_phase == DesktopPhase.CanvasActive)
        {
            _gpu?.ShowOverlay(_handles.Progman);
            RenderCurrentFrameInternal(0);
        }
    }

    #region Interactive Canvas Input Handlers (UI Thread)

    private void OnCanvasMouseWheel(int delta)
    {
        if (_disposed || !_settings.Enabled) return;
        CloseRenameBox();
        _engine.AddWheelImpulse(delta);
    }

    private void OnCanvasMouseDown(Point pt, bool isRight)
    {
        if (_disposed || _phase != DesktopPhase.CanvasActive) return;
        CloseRenameBox();

        var hit = HitTestIconAtScreenPoint(pt);
        bool ctrl = (Control.ModifierKeys & Keys.Control) != 0;

        if (isRight)
        {
            lock (_stateLock)
            {
                if (hit != null)
                {
                    if (!_selectedKeys.Contains(hit.Key))
                    {
                        _selectedKeys.Clear();
                        _selectedKeys.Add(hit.Key);
                    }
                }
                else
                {
                    _selectedKeys.Clear();
                }
            }
            RenderCurrentFrameInternal(_engine.CurrentViewportX);
            return;
        }

        // Left button down
        _pressPt = pt;
        _currentPt = pt;
        _dragStartViewportX = _engine.CurrentViewportX;
        _externalHoverStartTick = 0;

        if (hit != null)
        {
            lock (_stateLock)
            {
                if (ctrl)
                {
                    if (!_selectedKeys.Add(hit.Key)) _selectedKeys.Remove(hit.Key);
                }
                else if (!_selectedKeys.Contains(hit.Key))
                {
                    _selectedKeys.Clear();
                    _selectedKeys.Add(hit.Key);
                }
            }
            _pointerMode = PointerMode.PendingIconDrag;
            Win32.SetCapture(_gpu!.OverlayHandle);
        }
        else
        {
            if (!ctrl)
            {
                lock (_stateLock) _selectedKeys.Clear();
            }
            _pointerMode = PointerMode.Marquee;
            Win32.SetCapture(_gpu!.OverlayHandle);
        }

        RenderCurrentFrameInternal(_engine.CurrentViewportX);
    }

    private void OnCanvasMouseMove(Point pt)
    {
        if (_disposed || _phase != DesktopPhase.CanvasActive || _oleDragActive) return;
        _currentPt = pt;

        if (_pointerMode == PointerMode.PendingIconDrag)
        {
            if (Math.Abs(pt.X - _pressPt.X) > _cxDrag || Math.Abs(pt.Y - _pressPt.Y) > _cyDrag)
            {
                _pointerMode = PointerMode.DraggingIcons;
                _edgeScrollTimer.Start();
            }
            else
            {
                return;
            }
        }

        if (_pointerMode == PointerMode.DraggingIcons)
        {
            // Keep dragging inside edge-scroll zones smoothly across 3W instead of prematurely starting OLE drag-out
            bool inEdgeZone = pt.X < EdgeScrollZonePx || pt.X > _handles.ScreenWidth - EdgeScrollZonePx;
            if (!inEdgeZone)
            {
                Win32.GetCursorPos(out var screenCursor);
                IntPtr winUnder = Win32.WindowFromPoint(screenCursor);
                if (IsExternalDropTargetWindow(winUnder))
                {
                    // Require a brief 140ms dwell over an external app window before handing off to OLE SHDoDragDrop:
                    // - Swiping an icon quickly across an open window to another spot on the desktop stays 100% on our 320Hz canvas.
                    // - Hovering over QQ/WeChat/Explorer (>140ms) seamlessly activates native OLE drag-out!
                    // - Virtual-only items (like Recycle Bin without a file path) stay on canvas.
                    long now = Environment.TickCount64;
                    if (_externalHoverStartTick == 0)
                    {
                        _externalHoverStartTick = now;
                    }
                    else if (now - _externalHoverStartTick >= 140 && HasSelectedFileSystemItem())
                    {
                        _externalHoverStartTick = 0;
                        BeginOleDragOut();
                        return;
                    }
                }
                else
                {
                    _externalHoverStartTick = 0;
                }
            }
            else
            {
                _externalHoverStartTick = 0;
            }

            // Highlight folder or Recycle Bin drop target if hovering over a non-selected folder/bin
            var target = HitTestIconAtScreenPoint(pt);
            string? nextDropTarget = null;
            if (target != null && target.ShellItem != null &&
                (target.ShellItem.IsFolder || target.ShellItem.IsRecycleBin))
            {
                lock (_stateLock)
                {
                    if (!_selectedKeys.Contains(target.Key)) nextDropTarget = target.Key;
                }
            }
            _dropTargetKey = nextDropTarget;

            RenderCurrentFrameInternal(_engine.CurrentViewportX);
            return;
        }

        if (_pointerMode == PointerMode.Marquee)
        {
            UpdateMarqueeSelection(_pressPt, _currentPt);
            RenderCurrentFrameInternal(_engine.CurrentViewportX);
            return;
        }

        // Hover tracking (re-render ONLY when hovered icon changes -> 0% GPU idle!)
        var hit = HitTestIconAtScreenPoint(pt);
        string? newHover = hit?.Key;
        if (!string.Equals(newHover, _hoveredKey, StringComparison.OrdinalIgnoreCase))
        {
            _hoveredKey = newHover;
            RenderCurrentFrameInternal(_engine.CurrentViewportX);
        }
    }

    private void OnCanvasMouseUp(Point pt, bool isRight)
    {
        if (_disposed || _phase != DesktopPhase.CanvasActive) return;

        if (isRight)
        {
            ShowNativeContextMenuAt(pt);
            return;
        }

        _edgeScrollTimer.Stop();

        // CRITICAL: Save and reset _pointerMode BEFORE calling ReleaseCapture(), because
        // ReleaseCapture() synchronously fires WM_CAPTURECHANGED -> OnCanvasCaptureLost(),
        // which would otherwise wipe _pointerMode to None before CompleteInternalIconDrop() can run!
        var mode = _pointerMode;
        _pointerMode = PointerMode.None;
        _dropTargetKey = null;
        _externalHoverStartTick = 0;

        Win32.ReleaseCapture();

        if (mode == PointerMode.DraggingIcons)
        {
            CompleteInternalIconDrop(pt);
        }
        else if (mode == PointerMode.PendingIconDrag)
        {
            // Plain click on an already-selected icon without Ctrl -> narrow selection to that single icon
            bool ctrl = (Control.ModifierKeys & Keys.Control) != 0;
            if (!ctrl)
            {
                var hit = HitTestIconAtScreenPoint(pt);
                if (hit != null)
                {
                    lock (_stateLock)
                    {
                        if (_selectedKeys.Count > 1 && _selectedKeys.Contains(hit.Key))
                        {
                            _selectedKeys.Clear();
                            _selectedKeys.Add(hit.Key);
                        }
                    }
                }
            }
        }

        RenderCurrentFrameInternal(_engine.CurrentViewportX);
    }

    private void OnCanvasDoubleClick(Point pt)
    {
        if (_disposed || _phase != DesktopPhase.CanvasActive) return;
        CloseRenameBox();

        var hit = HitTestIconAtScreenPoint(pt);
        if (hit?.ShellItem != null)
        {
            var shellItem = hit.ShellItem;
            var name = hit.DisplayName;
            DebugLogger.Log("Action", $"Open '{name}'");
            // Launch off the UI thread so ShellExecuteEx never freezes the 320Hz canvas or mouse cursor!
            Task.Run(() => DesktopShellService.OpenItem(shellItem));
        }
    }

    private void OnCanvasKeyDown(Keys key)
    {
        if (_disposed || _phase != DesktopPhase.CanvasActive) return;
        bool ctrl = (Control.ModifierKeys & Keys.Control) != 0;
        bool shift = (Control.ModifierKeys & Keys.Shift) != 0;

        if (key == Keys.Escape)
        {
            _edgeScrollTimer.Stop();
            _pointerMode = PointerMode.None;
            _dropTargetKey = null;
            lock (_stateLock) _selectedKeys.Clear();
            RenderCurrentFrameInternal(_engine.CurrentViewportX);
            return;
        }

        if (ctrl && key == Keys.A)
        {
            lock (_stateLock)
            {
                foreach (var ic in _icons) _selectedKeys.Add(ic.Key);
            }
            RenderCurrentFrameInternal(_engine.CurrentViewportX);
            return;
        }

        if (ctrl && key == Keys.V)
        {
            DesktopShellService.InvokeBackgroundVerb(_gpu!.OverlayHandle, "paste");
            return;
        }

        var selected = GetSelectedIconsSnapshot();
        if (selected.Count == 0) return;

        if (key == Keys.Enter)
        {
            foreach (var ic in selected)
            {
                if (ic.ShellItem != null) DesktopShellService.OpenItem(ic.ShellItem);
            }
        }
        else if (key == Keys.F2 && selected.Count == 1)
        {
            BeginInlineRename(selected[0]);
        }
        else if (key == Keys.Delete)
        {
            var items = selected.Where(i => i.ShellItem != null).Select(i => i.ShellItem!).ToList();
            if (items.Count > 0)
            {
                DesktopShellService.DeleteItems(_gpu!.OverlayHandle, items, permanent: shift);
            }
        }
        else if (ctrl && key == Keys.C)
        {
            var items = selected.Where(i => i.ShellItem != null).Select(i => i.ShellItem!).ToList();
            DesktopShellService.InvokeItemVerb(_gpu!.OverlayHandle, items, "copy");
        }
        else if (ctrl && key == Keys.X)
        {
            var items = selected.Where(i => i.ShellItem != null).Select(i => i.ShellItem!).ToList();
            DesktopShellService.InvokeItemVerb(_gpu!.OverlayHandle, items, "cut");
        }
    }

    private void OnCanvasCaptureLost()
    {
        if (_pointerMode != PointerMode.None && !_oleDragActive)
        {
            _edgeScrollTimer.Stop();
            _pointerMode = PointerMode.None;
            _dropTargetKey = null;
            _externalHoverStartTick = 0;
            RenderCurrentFrameInternal(_engine.CurrentViewportX);
        }
    }

    private bool HasSelectedFileSystemItem()
    {
        lock (_stateLock)
        {
            foreach (var ic in _icons)
            {
                if (_selectedKeys.Contains(ic.Key) && !string.IsNullOrEmpty(ic.ShellItem?.FullPath))
                    return true;
            }
        }
        return false;
    }

    private void OnCanvasFilesDropped(string[] files, Point dropPt)
    {
        if (_disposed || files.Length == 0) return;

        bool copy = (Control.ModifierKeys & Keys.Control) != 0;

        // Check if the dropped files are ALREADY desktop icons (happens when user drags a desktop icon
        // over an open app window -> OLE SHDoDragDrop engages -> user moves back onto the desktop & releases).
        // Moving them back onto desktopDir via SHFileOperation triggers Windows' "替换或跳过文件" error!
        // Instead, treat it seamlessly as an internal desktop reposition / folder drop!
        List<TrackedIcon> matchedDesktopIcons = new();
        lock (_stateLock)
        {
            foreach (var f in files)
            {
                if (string.IsNullOrEmpty(f)) continue;
                var match = _icons.FirstOrDefault(ic =>
                    !string.IsNullOrEmpty(ic.ShellItem?.FullPath) &&
                    string.Equals(ic.ShellItem.FullPath, f, StringComparison.OrdinalIgnoreCase));
                if (match != null) matchedDesktopIcons.Add(match);
            }
        }

        if (!copy && matchedDesktopIcons.Count == files.Length)
        {
            RepositionIconsDroppedFromOle(matchedDesktopIcons, dropPt);
            return;
        }

        string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

        // Remember where user dropped so FileSystemWatcher places the new icons right here!
        _pendingExternalDropVirtualPt = new Point((int)Math.Round(_engine.ScreenToVirtualX(dropPt.X)), dropPt.Y);
        _pendingDropExpireTick = Environment.TickCount64 + 3000;

        DebugLogger.Log("DropIn", $"External drop of {files.Length} file(s) @ ({dropPt.X},{dropPt.Y}) copy={copy}");
        DesktopShellService.MoveOrCopyFilesToFolder(_gpu!.OverlayHandle, files, desktopDir, copy);
    }

    private void RepositionIconsDroppedFromOle(List<TrackedIcon> droppedIcons, Point dropPt)
    {
        if (droppedIcons.Count == 0) return;

        var droppedKeys = new HashSet<string>(droppedIcons.Select(i => i.Key), StringComparer.OrdinalIgnoreCase);

        // Support dropping onto a desktop Folder or Recycle Bin even after passing over an external window!
        var dropTarget = HitTestIconAtScreenPoint(dropPt);
        if (dropTarget?.ShellItem != null && !droppedKeys.Contains(dropTarget.Key))
        {
            if (dropTarget.ShellItem.IsRecycleBin)
            {
                var items = droppedIcons.Where(i => i.ShellItem != null).Select(i => i.ShellItem!).ToList();
                DesktopShellService.DeleteItems(_gpu!.OverlayHandle, items, permanent: false);
                return;
            }
            if (dropTarget.ShellItem.IsFolder && !string.IsNullOrEmpty(dropTarget.ShellItem.FullPath))
            {
                var paths = droppedIcons.Where(i => !string.IsNullOrEmpty(i.ShellItem?.FullPath)).Select(i => i.ShellItem!.FullPath!).ToList();
                if (paths.Count > 0)
                {
                    DesktopShellService.MoveOrCopyFilesToFolder(_gpu!.OverlayHandle, paths, dropTarget.ShellItem.FullPath, copy: false);
                    return;
                }
            }
        }

        double dropVirtX = _engine.ScreenToVirtualX(dropPt.X - _iconSpacingX * 0.5);
        int dropVirtY = ClampToVisibleY((int)Math.Round(dropPt.Y - _iconSpacingY * 0.35));

        lock (_stateLock)
        {
            var occupied = new HashSet<(int col, int row)>();
            foreach (var ic in _icons)
            {
                if (droppedKeys.Contains(ic.Key)) continue;
                occupied.Add((SnapCol(ic.VirtualX), SnapRow(ic.VirtualY)));
            }

            // Anchor first icon to dropPt and preserve relative offsets for multi-select
            double anchorVx = droppedIcons[0].VirtualX;
            int anchorVy = droppedIcons[0].VirtualY;

            foreach (var ic in droppedIcons)
            {
                double relDx = _settings.BoundaryMode == BoundaryMode.WrapAround
                    ? VirtualSpaceEngine.WrapSigned(ic.VirtualX - anchorVx, _engine.TotalWidth)
                    : (ic.VirtualX - anchorVx);
                int relDy = ic.VirtualY - anchorVy;

                double rawVx = dropVirtX + relDx;
                if (_settings.BoundaryMode == BoundaryMode.WrapAround)
                {
                    rawVx = VirtualSpaceEngine.WrapPositive(rawVx, _engine.TotalWidth);
                }
                int rawVy = ClampToVisibleY(dropVirtY + relDy);

                int col = SnapCol(rawVx);
                int row = SnapRow(rawVy);
                (col, row) = FindNearestFreeCell(col, row, occupied);
                occupied.Add((col, row));

                double finalVx = _gridOriginX + col * _iconSpacingX;
                if (_settings.BoundaryMode == BoundaryMode.WrapAround)
                {
                    finalVx = VirtualSpaceEngine.WrapPositive(finalVx, _engine.TotalWidth);
                }
                ic.VirtualX = finalVx;
                ic.VirtualY = ClampToVisibleY(_gridOriginY + row * _iconSpacingY);
            }

            _selectedKeys.Clear();
            foreach (var k in droppedKeys) _selectedKeys.Add(k);
        }

        SaveVirtualLayoutSnapshot();
        RenderCurrentFrameInternal(_engine.CurrentViewportX);
        DebugLogger.Log("Drop", $"Repositioned {droppedIcons.Count} icon(s) back onto desktop @ ({dropPt.X},{dropPt.Y}) cleanly after crossing window.");
    }

    private void OnEdgeScrollTick(object? sender, EventArgs e)
    {
        if (_pointerMode != PointerMode.DraggingIcons || _disposed)
        {
            _edgeScrollTimer.Stop();
            return;
        }

        if (_currentPt.X < EdgeScrollZonePx)
        {
            _engine.AddWheelImpulse(65); // Scroll left smoothly while holding icons!
        }
        else if (_currentPt.X > _handles.ScreenWidth - EdgeScrollZonePx)
        {
            _engine.AddWheelImpulse(-65); // Scroll right smoothly while holding icons!
        }
    }

    private void CompleteInternalIconDrop(Point upPt)
    {
        var selected = GetSelectedIconsSnapshot();
        if (selected.Count == 0) return;

        // Check if dropped onto a Folder or Recycle Bin icon
        var dropTarget = HitTestIconAtScreenPoint(upPt);
        if (dropTarget?.ShellItem != null && !selected.Any(s => s.Key == dropTarget.Key))
        {
            if (dropTarget.ShellItem.IsRecycleBin)
            {
                var items = selected.Where(i => i.ShellItem != null).Select(i => i.ShellItem!).ToList();
                DesktopShellService.DeleteItems(_gpu!.OverlayHandle, items, permanent: false);
                return;
            }
            if (dropTarget.ShellItem.IsFolder && !string.IsNullOrEmpty(dropTarget.ShellItem.FullPath))
            {
                var paths = selected.Where(i => !string.IsNullOrEmpty(i.ShellItem?.FullPath)).Select(i => i.ShellItem!.FullPath!).ToList();
                bool copy = (Control.ModifierKeys & Keys.Control) != 0;
                if (paths.Count > 0)
                {
                    DesktopShellService.MoveOrCopyFilesToFolder(_gpu!.OverlayHandle, paths, dropTarget.ShellItem.FullPath, copy);
                    return;
                }
            }
        }

        // Standard ultrawide virtual canvas drop!
        double currentVp = _engine.CurrentViewportX;
        double vpDelta = _settings.BoundaryMode == BoundaryMode.WrapAround
            ? VirtualSpaceEngine.WrapSigned(currentVp - _dragStartViewportX, _engine.TotalWidth)
            : currentVp - _dragStartViewportX;

        double dx = (upPt.X - _pressPt.X) + vpDelta;
        int dy = upPt.Y - _pressPt.Y;

        lock (_stateLock)
        {
            var occupied = new HashSet<(int col, int row)>();
            foreach (var ic in _icons)
            {
                if (_selectedKeys.Contains(ic.Key)) continue;
                occupied.Add((SnapCol(ic.VirtualX), SnapRow(ic.VirtualY)));
            }

            foreach (var ic in selected)
            {
                double rawVx = ic.VirtualX + dx;
                if (_settings.BoundaryMode == BoundaryMode.WrapAround)
                {
                    rawVx = VirtualSpaceEngine.WrapPositive(rawVx, _engine.TotalWidth);
                }
                int rawVy = ClampToVisibleY(ic.VirtualY + dy);

                // Snap cleanly to native Win11 desktop grid & avoid stacking two icons on the exact same cell
                int col = SnapCol(rawVx);
                int row = SnapRow(rawVy);
                (col, row) = FindNearestFreeCell(col, row, occupied);
                occupied.Add((col, row));

                double finalVx = _gridOriginX + col * _iconSpacingX;
                if (_settings.BoundaryMode == BoundaryMode.WrapAround)
                {
                    finalVx = VirtualSpaceEngine.WrapPositive(finalVx, _engine.TotalWidth);
                }
                int finalVy = ClampToVisibleY(_gridOriginY + row * _iconSpacingY);

                ic.VirtualX = finalVx;
                ic.VirtualY = finalVy;
            }
        }

        SaveVirtualLayoutSnapshot();
        DebugLogger.Log("Drop", $"Moved {selected.Count} icon(s) seamlessly on 320Hz canvas (vp={currentVp:F0}, zero flash)");
    }

    private void BeginOleDragOut()
    {
        var selected = GetSelectedIconsSnapshot();
        var items = selected.Where(i => i.ShellItem != null).Select(i => i.ShellItem!).ToList();
        if (items.Count == 0) return;

        _edgeScrollTimer.Stop();
        _pointerMode = PointerMode.None;
        _dropTargetKey = null;
        Win32.ReleaseCapture();
        RenderCurrentFrameInternal(_engine.CurrentViewportX);

        _oleDragActive = true;
        try
        {
            DebugLogger.Log("DragOut", $"Handing off {items.Count} icon(s) to native OLE SHDoDragDrop...");
            DesktopShellService.StartOleDragOut(_gpu!.OverlayHandle, items);
        }
        finally
        {
            _oleDragActive = false;
        }
    }

    private bool IsExternalDropTargetWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || _gpu == null) return false;
        if (hwnd == _gpu.OverlayHandle || hwnd == _handles.Progman || hwnd == _handles.DefView || hwnd == _handles.ListView)
            return false;

        IntPtr root = Win32.GetAncestor(hwnd, Win32.GA_ROOT);
        if (root == _gpu.OverlayHandle || root == _handles.Progman ||
            (_handles.DesktopWorkerW != IntPtr.Zero && root == _handles.DesktopWorkerW))
            return false;

        // Ignore click-through/non-activating overlays (e.g. AMD Adrenalin, RTSS) and shell edge/input surfaces
        uint ex = Win32.GetWindowLong(root, Win32.GWL_EXSTYLE);
        if ((ex & (Win32.WS_EX_TRANSPARENT | Win32.WS_EX_NOACTIVATE)) != 0)
            return false;

        string cls = Win32.GetClassNameString(hwnd);
        string rootCls = root == hwnd ? cls : Win32.GetClassNameString(root);
        if (cls is "WPEDesktopDX11Window" or "EdgeUiInputTopWndClass" or "DummyDWMListenerWindow" ||
            rootCls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "EdgeUiInputTopWndClass" or
            "DummyDWMListenerWindow" or "Windows.UI.Core.CoreWindow")
        {
            return false;
        }

        return true;
    }

    private void ShowNativeContextMenuAt(Point pt)
    {
        if (_gpu == null) return;
        var hit = HitTestIconAtScreenPoint(pt);

        if (hit != null)
        {
            var selected = GetSelectedIconsSnapshot();
            var items = selected.Where(i => i.ShellItem != null).Select(i => i.ShellItem!).ToList();
            if (items.Count > 0)
            {
                TrackedIcon renameTarget = selected[0];
                DesktopShellService.ShowItemContextMenu(
                    _gpu.OverlayHandle,
                    items,
                    pt,
                    onRenameRequested: () => BeginInlineRename(renameTarget),
                    installMenuMsgHook: hook => _gpu.InstallMenuMessageHook(hook));
                return;
            }
        }

        // Empty desktop -> native Windows Desktop background context menu!
        _pendingExternalDropVirtualPt = new Point((int)Math.Round(_engine.ScreenToVirtualX(pt.X)), pt.Y);
        _pendingDropExpireTick = Environment.TickCount64 + 60000;
        DesktopShellService.ShowBackgroundContextMenu(
            _gpu.OverlayHandle,
            pt,
            installMenuMsgHook: hook => _gpu.InstallMenuMessageHook(hook));
        // Reset 8s creation window AFTER menu closes so lingering in submenu never expires the target spot!
        _pendingDropExpireTick = Environment.TickCount64 + 8000;
    }

    private void BeginInlineRename(TrackedIcon icon)
    {
        if (icon.ShellItem == null || _gpu == null) return;
        CloseRenameBox();

        double vp = _engine.CurrentViewportX;
        double sx = _engine.VirtualToScreenX(icon.VirtualX, vp);
        int left = (int)Math.Round(sx + icon.ItemBoundsOffsetX);
        int top = icon.VirtualY + icon.ItemBoundsOffsetY + Math.Max(48, icon.BoundsHeight - 44);
        int width = Math.Max(100, icon.BoundsWidth + 16);

        _renameFont?.Dispose();
        _renameFont = new Font("Segoe UI", 9.5f);
        var tb = new TextBox
        {
            Text = icon.ShellItem.EditingName,
            BorderStyle = BorderStyle.FixedSingle,
            TextAlign = HorizontalAlignment.Center,
            Font = _renameFont,
            Dock = DockStyle.Fill
        };

        bool committed = false;
        void Commit(bool save)
        {
            if (committed) return;
            committed = true;
            string newText = tb.Text.Trim();
            CloseRenameBox();
            if (save && !string.IsNullOrEmpty(newText) && newText != icon.ShellItem.EditingName)
            {
                string oldKey = icon.Key;
                if (DesktopShellService.RenameItem(_gpu.OverlayHandle, icon.ShellItem, newText))
                {
                    string newKey = icon.ShellItem.Key;
                    lock (_stateLock)
                    {
                        icon.DisplayName = icon.ShellItem.DisplayName;
                        if (!string.Equals(oldKey, newKey, StringComparison.OrdinalIgnoreCase))
                        {
                            icon.Key = newKey;
                            _iconsByKey.Remove(oldKey);
                            _iconsByKey[newKey] = icon;
                            if (_selectedKeys.Remove(oldKey)) _selectedKeys.Add(newKey);
                            if (string.Equals(_hoveredKey, oldKey, StringComparison.OrdinalIgnoreCase)) _hoveredKey = newKey;
                        }
                    }
                    _gpu.RenameSpriteKey(oldKey, newKey);
                    byte[]? bgra = DesktopShellService.RenderFallbackSpriteBgra(icon.ShellItem, icon.BoundsWidth, icon.BoundsHeight, _handles.Dpi);
                    if (bgra != null)
                    {
                        _gpu.UploadSpriteBgra(newKey, bgra, icon.BoundsWidth, icon.BoundsHeight);
                    }
                    SaveVirtualLayoutSnapshot();
                    RenderCurrentFrameInternal(_engine.CurrentViewportX);
                }
            }
        }

        tb.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Commit(true); }
            else if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; Commit(false); }
        };
        tb.LostFocus += (_, _) => Commit(true);

        _renameForm = new Form
        {
            FormBorderStyle = FormBorderStyle.None,
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual,
            TopMost = true,
            Bounds = new Rectangle(Math.Clamp(left - 8, 4, _handles.ScreenWidth - width - 4), Math.Clamp(top, 4, _handles.WorkHeight - 30), width, 26)
        };
        _renameForm.Controls.Add(tb);
        _renameForm.Show();
        tb.Focus();
        tb.SelectAll();
    }

    private void CloseRenameBox()
    {
        if (_renameForm != null)
        {
            var f = _renameForm;
            _renameForm = null;
            if (!f.IsDisposed) f.Close();
            f.Dispose();
        }
        _renameFont?.Dispose();
        _renameFont = null;
    }

    #endregion

    #region Real-Time FileSystemWatcher Sync

    private void StartDesktopWatchers()
    {
        StopDesktopWatchers();
        _userDesktopWatcher = CreateWatcher(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        _publicDesktopWatcher = CreateWatcher(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
    }

    private FileSystemWatcher? CreateWatcher(string path)
    {
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return null;
        try
        {
            var w = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = false,
                // Omit LastWrite to prevent download/autosave storms triggering full desktop Shell re-enumerations
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
            };
            FileSystemEventHandler onChange = (_, _) => _fsSyncDebounceTimer.Change(180, Timeout.Infinite);
            RenamedEventHandler onRename = (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.OldFullPath) && !string.IsNullOrEmpty(e.FullPath))
                {
                    _pendingRenames.Enqueue((e.OldFullPath, e.FullPath));
                }
                _fsSyncDebounceTimer.Change(180, Timeout.Infinite);
            };
            w.Created += onChange;
            w.Deleted += onChange;
            w.Renamed += onRename;
            w.EnableRaisingEvents = true;
            return w;
        }
        catch
        {
            return null;
        }
    }

    private void StopDesktopWatchers()
    {
        _userDesktopWatcher?.Dispose();
        _userDesktopWatcher = null;
        _publicDesktopWatcher?.Dispose();
        _publicDesktopWatcher = null;
    }

    private void SyncShellItemsFromDisk()
    {
        if (_disposed || !_hasInitialized || _gpu == null) return;

        var freshShell = DesktopShellService.EnumerateDesktopItems();
        if (freshShell.Count == 0) return;

        var freshByKey = new Dictionary<string, DesktopShellItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in freshShell) freshByKey[item.Key] = item;

        bool changed = false;
        var liveKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var newlyAdded = new List<TrackedIcon>();

        lock (_stateLock)
        {
            // Apply pending external Explorer renames in-place so renamed icons keep their virtual coordinates!
            while (_pendingRenames.TryDequeue(out var rn))
            {
                if (_iconsByKey.TryGetValue(rn.OldPath, out var existing) && freshByKey.TryGetValue(rn.NewPath, out var updatedItem))
                {
                    existing.Key = updatedItem.Key;
                    existing.ShellItem = updatedItem;
                    existing.DisplayName = updatedItem.DisplayName;
                    _iconsByKey.Remove(rn.OldPath);
                    _iconsByKey[updatedItem.Key] = existing;
                    if (_selectedKeys.Remove(rn.OldPath)) _selectedKeys.Add(updatedItem.Key);
                    if (string.Equals(_hoveredKey, rn.OldPath, StringComparison.OrdinalIgnoreCase)) _hoveredKey = updatedItem.Key;
                    _gpu.RenameSpriteKey(rn.OldPath, updatedItem.Key);
                    newlyAdded.Add(existing);
                    changed = true;
                    DebugLogger.Log("Sync", $"Preserved position on rename: '{Path.GetFileName(rn.OldPath)}' -> '{updatedItem.DisplayName}'");
                }
            }

            // Remove deleted filesystem icons (keep virtual icons only if still present in freshShell)
            for (int i = _icons.Count - 1; i >= 0; i--)
            {
                var ic = _icons[i];
                if (freshByKey.TryGetValue(ic.Key, out var updated))
                {
                    ic.ShellItem = updated;
                    if (!string.Equals(ic.DisplayName, updated.DisplayName, StringComparison.Ordinal))
                    {
                        ic.DisplayName = updated.DisplayName;
                        newlyAdded.Add(ic);
                    }
                    liveKeys.Add(ic.Key);
                }
                else
                {
                    _iconsByKey.Remove(ic.Key);
                    _selectedKeys.Remove(ic.Key);
                    _icons.RemoveAt(i);
                    changed = true;
                    DebugLogger.Log("Sync", $"Removed deleted icon '{ic.DisplayName}'");
                }
            }

            // Build occupied cells on origin screen for new icons
            var occupied = new HashSet<(int col, int row)>();
            foreach (var ic in _icons) occupied.Add((SnapCol(ic.VirtualX), SnapRow(ic.VirtualY)));

            Point? dropHint = Environment.TickCount64 <= _pendingDropExpireTick ? _pendingExternalDropVirtualPt : null;

            foreach (var item in freshShell)
            {
                if (_iconsByKey.ContainsKey(item.Key) || _ignoredHiddenShellKeys.Contains(item.Key)) continue;
                if (string.IsNullOrEmpty(item.FullPath)) continue; // Never spawn hidden virtual shell namespaces on file watcher tick

                int startCol = dropHint.HasValue ? SnapCol(dropHint.Value.X) : 0;
                int startRow = dropHint.HasValue ? SnapRow(dropHint.Value.Y) : 0;
                var (col, row) = FindNearestFreeCell(startCol, startRow, occupied);
                occupied.Add((col, row));

                double vx = _gridOriginX + col * _iconSpacingX;
                if (_settings.BoundaryMode == BoundaryMode.WrapAround)
                {
                    vx = VirtualSpaceEngine.WrapPositive(vx, _engine.TotalWidth);
                }
                int vy = ClampToVisibleY(_gridOriginY + row * _iconSpacingY);

                var ic = new TrackedIcon
                {
                    Key = item.Key,
                    ShellItem = item,
                    DisplayName = item.DisplayName,
                    OriginalX = ClampToVisibleX((int)vx),
                    OriginalY = vy,
                    VirtualX = vx,
                    VirtualY = vy,
                    ItemBoundsOffsetX = _medianBoundsOffsetX,
                    ItemBoundsOffsetY = _medianBoundsOffsetY,
                    BoundsWidth = _medianBoundsWidth,
                    BoundsHeight = _medianBoundsHeight
                };

                _icons.Add(ic);
                _iconsByKey[ic.Key] = ic;
                liveKeys.Add(ic.Key);
                newlyAdded.Add(ic);
                changed = true;
                DebugLogger.Log("Sync", $"Added new icon '{ic.DisplayName}' @ virt=({ic.VirtualX:F0},{ic.VirtualY})");
            }
        }

        if (newlyAdded.Count > 0)
        {
            foreach (var ic in newlyAdded)
            {
                if (ic.ShellItem == null) continue;
                byte[]? bgra = DesktopShellService.RenderFallbackSpriteBgra(ic.ShellItem, ic.BoundsWidth, ic.BoundsHeight, _handles.Dpi);
                if (bgra != null)
                {
                    _gpu.UploadSpriteBgra(ic.Key, bgra, ic.BoundsWidth, ic.BoundsHeight);
                }
            }
        }

        if (changed)
        {
            _gpu.PruneDeletedSprites(liveKeys);
            SaveVirtualLayoutSnapshot();
            if (_phase == DesktopPhase.CanvasActive)
            {
                RenderCurrentFrameInternal(_engine.CurrentViewportX);
            }
        }
    }

    #endregion

    #region Rendering & Hit-Testing Helpers

    private void RenderCurrentFrameInternal(double viewportX)
    {
        if (_gpu == null || _disposed) return;

        // Serialize reusable scratch buffers across RenderLoop, UI input thread, and STA sync thread (P0-2)
        lock (_renderFrameLock)
        {
            if (_disposed) return;
            _drawItemsBuffer.Clear();
            _dragGhostBuffer.Clear();
            _backdropBoxesBuffer.Clear();

            double renderVp = _gpu.PixelSnapPointSample ? Math.Round(viewportX) : viewportX;
            bool isDragging = _pointerMode == PointerMode.DraggingIcons;
            int dragDx = _currentPt.X - _pressPt.X;
            int dragDy = _currentPt.Y - _pressPt.Y;

            DesktopGpuRenderer.UiBoxItem? marquee = null;
            if (_pointerMode == PointerMode.Marquee)
            {
                float mx = Math.Min(_pressPt.X, _currentPt.X);
                float my = Math.Min(_pressPt.Y, _currentPt.Y);
                float mw = Math.Abs(_currentPt.X - _pressPt.X);
                float mh = Math.Abs(_currentPt.Y - _pressPt.Y);
                if (mw > 2 && mh > 2)
                {
                    marquee = new DesktopGpuRenderer.UiBoxItem(mx, my, mw, mh, MarqueeFill, MarqueeBorder, 1f);
                }
            }

            lock (_stateLock)
            {
                for (int i = 0; i < _icons.Count; i++)
                {
                    var ic = _icons[i];
                    if (!_gpu.TryGetSprite(ic.Key, out var sprite) || sprite == null) continue;

                    bool isSelected = _selectedKeys.Contains(ic.Key);
                    bool isHovered = string.Equals(ic.Key, _hoveredKey, StringComparison.OrdinalIgnoreCase);
                    bool isDropTarget = string.Equals(ic.Key, _dropTargetKey, StringComparison.OrdinalIgnoreCase);

                    double cellScreenLeft = _engine.VirtualToScreenX(ic.VirtualX + ic.ItemBoundsOffsetX + ic.BoundsWidth * 0.5, renderVp) - ic.BoundsWidth * 0.5;
                    int cellScreenTop = ic.VirtualY + ic.ItemBoundsOffsetY;
                    bool visible = cellScreenLeft + ic.BoundsWidth > 0 && cellScreenLeft < _handles.ScreenWidth;

                    if (visible)
                    {
                        if (isDropTarget)
                        {
                            _backdropBoxesBuffer.Add(new DesktopGpuRenderer.UiBoxItem(
                                (float)cellScreenLeft, cellScreenTop, ic.BoundsWidth, ic.BoundsHeight,
                                DropTargetFill, DropTargetBorder, 1.5f));
                        }
                        else if (isSelected)
                        {
                            _backdropBoxesBuffer.Add(new DesktopGpuRenderer.UiBoxItem(
                                (float)cellScreenLeft, cellScreenTop, ic.BoundsWidth, ic.BoundsHeight,
                                SelectedFill, SelectedBorder, 1f));
                        }
                        else if (isHovered && !isDragging)
                        {
                            _backdropBoxesBuffer.Add(new DesktopGpuRenderer.UiBoxItem(
                                (float)cellScreenLeft, cellScreenTop, ic.BoundsWidth, ic.BoundsHeight,
                                HoverFill, HoverBorder, 1f));
                        }

                        double virtLeft = ic.VirtualX + ic.ItemBoundsOffsetX + sprite.OffsetFromItemLeft;
                        int screenY = ic.VirtualY + ic.ItemBoundsOffsetY + sprite.OffsetFromItemTop;
                        float alpha = (isDragging && isSelected) ? 0.35f : 1.0f;

                        _drawItemsBuffer.Add(new DesktopGpuRenderer.SpriteDrawItem(sprite, virtLeft, screenY, alpha));
                    }

                    // Floating 320Hz drag ghost follows cursor seamlessly even across edge-scrolled screens!
                    if (isDragging && isSelected)
                    {
                        double origScreenLeft = _engine.VirtualToScreenX(
                            ic.VirtualX + ic.ItemBoundsOffsetX + sprite.OffsetFromItemLeft + sprite.Width * 0.5,
                            _dragStartViewportX) - sprite.Width * 0.5;
                        int origScreenTop = ic.VirtualY + ic.ItemBoundsOffsetY + sprite.OffsetFromItemTop;
                        _dragGhostBuffer.Add(new DesktopGpuRenderer.SpriteDrawItem(
                            sprite,
                            origScreenLeft + dragDx,
                            origScreenTop + dragDy,
                            Alpha: 0.78f,
                            IsScreenSpace: true));
                    }
                }
            }

            _gpu.RenderInteractiveFrame(
                viewportX,
                _engine,
                _drawItemsBuffer,
                _backdropBoxesBuffer,
                _dragGhostBuffer,
                marquee);
        }
    }

    private TrackedIcon? HitTestIconAtScreenPoint(Point pt)
    {
        double vp = _engine.CurrentViewportX;
        lock (_stateLock)
        {
            for (int i = _icons.Count - 1; i >= 0; i--)
            {
                var ic = _icons[i];
                double left = _engine.VirtualToScreenX(ic.VirtualX + ic.ItemBoundsOffsetX + ic.BoundsWidth * 0.5, vp) - ic.BoundsWidth * 0.5;
                int top = ic.VirtualY + ic.ItemBoundsOffsetY;
                if (pt.X >= left && pt.X <= left + ic.BoundsWidth &&
                    pt.Y >= top && pt.Y <= top + ic.BoundsHeight)
                {
                    return ic;
                }
            }
        }
        return null;
    }

    private void UpdateMarqueeSelection(Point p1, Point p2)
    {
        var rect = Rectangle.FromLTRB(
            Math.Min(p1.X, p2.X),
            Math.Min(p1.Y, p2.Y),
            Math.Max(p1.X, p2.X),
            Math.Max(p1.Y, p2.Y));

        double vp = _engine.CurrentViewportX;
        lock (_stateLock)
        {
            _selectedKeys.Clear();
            foreach (var ic in _icons)
            {
                double left = _engine.VirtualToScreenX(ic.VirtualX + ic.ItemBoundsOffsetX + ic.BoundsWidth * 0.5, vp) - ic.BoundsWidth * 0.5;
                int top = ic.VirtualY + ic.ItemBoundsOffsetY;
                var cell = new Rectangle((int)left, top, ic.BoundsWidth, ic.BoundsHeight);
                if (rect.IntersectsWith(cell))
                {
                    _selectedKeys.Add(ic.Key);
                }
            }
        }
    }

    private List<TrackedIcon> GetSelectedIconsSnapshot()
    {
        lock (_stateLock)
        {
            return _icons.Where(i => _selectedKeys.Contains(i.Key)).ToList();
        }
    }

    private int SnapCol(double virtualX)
    {
        double v = _settings.BoundaryMode == BoundaryMode.WrapAround
            ? VirtualSpaceEngine.WrapPositive(virtualX, _engine.TotalWidth)
            : virtualX;
        return (int)Math.Round((v - _gridOriginX) / _iconSpacingX);
    }

    private int SnapRow(int virtualY)
    {
        int maxRows = Math.Max(1, (_handles.WorkHeight - _gridOriginY) / _iconSpacingY);
        int row = (int)Math.Round((virtualY - _gridOriginY) / (double)_iconSpacingY);
        return Math.Clamp(row, 0, maxRows - 1);
    }

    private (int col, int row) FindNearestFreeCell(int targetCol, int targetRow, HashSet<(int col, int row)> occupied)
    {
        int maxRows = Math.Max(1, (_handles.WorkHeight - _gridOriginY) / _iconSpacingY);
        int totalCols = Math.Max(1, _engine.TotalWidth / _iconSpacingX);

        int NormCol(int c) => _settings.BoundaryMode == BoundaryMode.WrapAround
            ? ((c % totalCols) + totalCols) % totalCols
            : Math.Clamp(c, 0, totalCols - 1);

        int nc = NormCol(targetCol);
        int nr = Math.Clamp(targetRow, 0, maxRows - 1);
        if (!occupied.Contains((nc, nr))) return (nc, nr);

        for (int radius = 1; radius < 32; radius++)
        {
            for (int dc = 0; dc <= radius; dc++)
            {
                int dr = radius - dc;
                int[] dcs = dc == 0 ? [0] : [dc, -dc];
                int[] drs = dr == 0 ? [0] : [dr, -dr];
                foreach (int sdc in dcs)
                {
                    foreach (int sdr in drs)
                    {
                        int cc = NormCol(nc + sdc);
                        int cr = nr + sdr;
                        if (cr < 0 || cr >= maxRows) continue;
                        if (!occupied.Contains((cc, cr))) return (cc, cr);
                    }
                }
            }
        }
        return (nc, nr);
    }

    private void RunOnUiThread(Action action)
    {
        if (_uiSyncContext != null && SynchronizationContext.Current != _uiSyncContext)
        {
            _uiSyncContext.Post(_ => action(), null);
        }
        else
        {
            action();
        }
    }

    private void UpdateTelemetry(double viewportX, double frameMs, int quads)
    {
        _emaFrameMs = _emaFrameMs == 0 ? frameMs : (_emaFrameMs * 0.85 + frameMs * 0.15);
        var t = DebugLogger.Telemetry;
        t.ViewportX = viewportX;
        t.LastFrameMs = frameMs;
        t.AvgFrameMs = _emaFrameMs;
        t.LastDirtyIcons = quads;
        t.TotalFrames++;
        if (_gpu != null)
        {
            t.LastGpuDrawMs = _gpu.LastGpuDrawMs;
            t.LastDrawQuads = _gpu.LastDrawQuadCount;
            t.CachedSprites = _gpu.CachedSpriteCount;
            t.OverlayZOrder = _gpu.LastZOrderInfo;
        }
    }

    public string GetDiagnosticSnapshot()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Engine: RouteA_NativeSpriteCanvas | Phase={_phase} | Sprites={_gpu?.CachedSpriteCount ?? 0} | Selected={_selectedKeys.Count}");
        sb.AppendLine($"Canvas: 0x{(_gpu?.OverlayHandle ?? IntPtr.Zero).ToInt64():X} vis={_gpu?.IsOverlayVisible ?? false} z={_gpu?.LastZOrderInfo ?? "-"}");
        sb.AppendLine($"NativeDefView=0x{_handles.DefView.ToInt64():X} vis={Win32.IsWindowVisible(_handles.DefView)} (Untouched Real Desktop!)");

        lock (_stateLock)
        {
            int sampleCount = Math.Min(3, _icons.Count);
            for (int i = 0; i < sampleCount; i++)
            {
                var ic = _icons[i];
                sb.AppendLine($"  icon[{i}] '{ic.DisplayName}': orig=({ic.OriginalX},{ic.OriginalY}) virt=({ic.VirtualX:F1},{ic.VirtualY}) shell={(ic.ShellItem != null)}");
            }
        }
        return sb.ToString();
    }

    #endregion

    #region Read-Only Native Desktop Reader (Startup Only)

    private readonly record struct RawDesktopIcon(
        int Index,
        string Key,
        string DisplayName,
        int X,
        int Y,
        bool HasBounds,
        int BoundsLeft,
        int BoundsTop,
        int BoundsRight,
        int BoundsBottom);

    /// <summary>
    /// Reads desktop icon positions & bounds using official IFolderView COM first (0 OpenProcess/VirtualAllocEx!).
    /// Falls back briefly to read-only LVM_GETITEMPOSITION only if COM fails, releasing explorer handle immediately.
    /// Converts DefView-relative coordinates into primary-monitor-local coordinates for multi-monitor setups (P1-1).
    /// </summary>
    private List<RawDesktopIcon> ReadDesktopIconsZeroInjectionOrFallback(bool includeBounds)
    {
        int offsetToLocalX = _handles.DefViewLeft - _handles.MonitorLeft;
        int offsetToLocalY = _handles.DefViewTop - _handles.MonitorTop;

        var comIcons = DesktopShellService.ReadDesktopIconsViaFolderView();
        if (comIcons != null && comIcons.Count > 0)
        {
            var result = new List<RawDesktopIcon>(comIcons.Count);
            var nameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            // Compute estimated cell size (exact bounds come from sprite/fallback or spacing)
            int estW = Math.Max(64, _iconSpacingX);
            int estH = Math.Max(80, _iconSpacingY - 18);

            for (int i = 0; i < comIcons.Count; i++)
            {
                var item = comIcons[i];
                int lx = item.X + offsetToLocalX;
                int ly = item.Y + offsetToLocalY;

                // Keep only icons sitting on the primary monitor in multi-monitor setups
                if (_handles.DefViewWidth > _handles.ScreenWidth + 8 &&
                    (lx + estW < -40 || lx > _handles.ScreenWidth + 40))
                {
                    continue;
                }

                string name = string.IsNullOrEmpty(item.ShellItem.DisplayName) ? $"__icon_{i}" : item.ShellItem.DisplayName;
                string key = name;
                if (nameCounts.TryGetValue(name, out int occ))
                {
                    occ++;
                    nameCounts[name] = occ;
                    key = $"{name}#{occ}";
                }
                else
                {
                    nameCounts[name] = 1;
                }

                result.Add(new RawDesktopIcon(
                    i,
                    key,
                    name,
                    lx,
                    ly,
                    includeBounds,
                    lx - Math.Max(0, (estW - 64) / 8),
                    ly,
                    lx + estW - Math.Max(0, (estW - 64) / 8),
                    ly + estH));
            }
            return result;
        }

        // Brief read-only fallback when IFolderView COM is unavailable (closes handle IMMEDIATELY!)
        try
        {
            AttachToExplorer(_handles);
            var raw = ReadAllDesktopIconsLocked(includeBounds);
            for (int i = 0; i < raw.Count; i++)
            {
                var r = raw[i];
                raw[i] = r with
                {
                    X = r.X + offsetToLocalX,
                    Y = r.Y + offsetToLocalY,
                    BoundsLeft = r.BoundsLeft + offsetToLocalX,
                    BoundsTop = r.BoundsTop + offsetToLocalY,
                    BoundsRight = r.BoundsRight + offsetToLocalX,
                    BoundsBottom = r.BoundsBottom + offsetToLocalY
                };
            }
            return raw;
        }
        finally
        {
            ReleaseExplorerResources();
        }
    }

    private unsafe List<RawDesktopIcon> ReadAllDesktopIconsLocked(bool includeBounds)
    {
        IntPtr lv = _handles.ListView;
        int count = (int)Win32.SendMessage(lv, Win32.LVM_GETITEMCOUNT, IntPtr.Zero, IntPtr.Zero).ToInt64();
        var result = new List<RawDesktopIcon>(Math.Max(0, count));
        if (count <= 0) return result;

        var nameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var textBytes = new byte[TextBufferChars * 2];

        for (int i = 0; i < count; i++)
        {
            Win32.SendMessage(lv, Win32.LVM_GETITEMPOSITION, (IntPtr)i, _remoteMem);
            Win32.POINT pt = default;
            Win32.ReadProcessMemory(_explorerProcess, _remoteMem, &pt, (UIntPtr)sizeof(Win32.POINT), out _);

            bool hasBounds = false;
            int bl = 0, bt = 0, br = 0, bb = 0;
            if (includeBounds)
            {
                var req = new Win32.RECT { Left = 0 };
                Win32.WriteProcessMemory(_explorerProcess, _remoteMem, &req, (UIntPtr)sizeof(Win32.RECT), out _);
                if (Win32.SendMessage(lv, Win32.LVM_GETITEMRECT, (IntPtr)i, _remoteMem) != IntPtr.Zero)
                {
                    Win32.RECT rc = default;
                    Win32.ReadProcessMemory(_explorerProcess, _remoteMem, &rc, (UIntPtr)sizeof(Win32.RECT), out _);
                    if (rc.Right > rc.Left && rc.Bottom > rc.Top)
                    {
                        hasBounds = true;
                        bl = rc.Left;
                        bt = rc.Top;
                        br = rc.Right;
                        bb = rc.Bottom;
                    }
                }
            }

            string name = ReadItemTextLocked(lv, i, textBytes);
            if (string.IsNullOrEmpty(name)) name = $"__icon_{i}";

            string key;
            if (nameCounts.TryGetValue(name, out int occ))
            {
                occ++;
                nameCounts[name] = occ;
                key = $"{name}#{occ}";
            }
            else
            {
                nameCounts[name] = 1;
                key = name;
            }

            result.Add(new RawDesktopIcon(i, key, name, pt.X, pt.Y, hasBounds, bl, bt, br, bb));
        }

        return result;
    }

    private unsafe string ReadItemTextLocked(IntPtr lv, int index, byte[] textBytes)
    {
        var lvi = new Win32.LVITEMW64
        {
            iSubItem = 0,
            pszText = _remoteTextPtr,
            cchTextMax = TextBufferChars
        };

        Win32.WriteProcessMemory(_explorerProcess, _remoteLvItemPtr, &lvi, (UIntPtr)sizeof(Win32.LVITEMW64), out _);

        int len = (int)Win32.SendMessage(lv, Win32.LVM_GETITEMTEXTW, (IntPtr)index, _remoteLvItemPtr).ToInt64();
        if (len <= 0) return string.Empty;

        len = Math.Min(len, TextBufferChars - 1);
        fixed (byte* pBuf = textBytes)
        {
            if (!Win32.ReadProcessMemory(_explorerProcess, _remoteTextPtr, pBuf, (UIntPtr)(len * 2), out _))
            {
                return string.Empty;
            }
        }

        return Encoding.Unicode.GetString(textBytes, 0, len * 2).TrimEnd('\0');
    }

    private void SaveVirtualLayoutSnapshot()
    {
        VirtualDesktopLayout layout;
        lock (_stateLock)
        {
            layout = new VirtualDesktopLayout
            {
                UpdatedAtUtc = DateTime.UtcNow,
                ScreenWidth = _handles.ScreenWidth,
                ScreenMultiplier = _settings.ScreenMultiplier,
                Icons = _icons.Select(i => new SavedVirtualIconPoint
                {
                    Key = i.Key,
                    VirtualX = i.VirtualX,
                    VirtualY = i.VirtualY
                }).ToList()
            };
        }

        StatePersistence.SaveVirtualLayout(layout);
    }

    private int ClampToVisibleX(int x)
    {
        int maxX = Math.Max(0, _handles.WorkWidth - Math.Max(48, _iconSpacingX / 2));
        return Math.Clamp(x, 0, maxX);
    }

    private int ClampToVisibleY(int y)
    {
        int maxY = Math.Max(0, _handles.WorkHeight - Math.Max(48, _iconSpacingY / 2));
        return Math.Clamp(y, 0, maxY);
    }

    private void ReleaseExplorerResources()
    {
        if (_explorerProcess != IntPtr.Zero)
        {
            if (_remoteMem != IntPtr.Zero)
            {
                Win32.VirtualFreeEx(_explorerProcess, _remoteMem, UIntPtr.Zero, Win32.MEM_RELEASE);
                _remoteMem = IntPtr.Zero;
            }
            Win32.CloseHandle(_explorerProcess);
            _explorerProcess = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopDesktopWatchers();
        _fsSyncDebounceTimer.Dispose();
        try { _fsSyncWake.Set(); } catch { }
        try { _fsSyncThread.Join(300); } catch { }
        _fsSyncWake.Dispose();
        _edgeScrollTimer.Stop();
        _edgeScrollTimer.Dispose();
        CloseRenameBox();
        lock (_nativeOpLock)
        {
            _gpu?.HideOverlay();
            ReleaseExplorerResources();
        }
    }

    #endregion
}
