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
        public DesktopGpuRenderer.CachedSprite? CachedSprite { get; set; }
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

    // Inline F2 rename overlay form & quick-search overlay
    private Form? _renameForm;
    private Font? _renameFont;
    private string? _renamingKey;
    private int _desktopIconSizePx;
    private QuickSearchOverlay? _quickSearch;

    // Real-time desktop filesystem watchers (User Desktop + Public Desktop) + dedicated STA sync thread
    private FileSystemWatcher? _userDesktopWatcher;
    private FileSystemWatcher? _publicDesktopWatcher;
    private readonly System.Threading.Timer _fsSyncDebounceTimer;
    private readonly AutoResetEvent _fsSyncWake = new(false);
    private readonly Thread _fsSyncThread;
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string OldPath, string NewPath)> _pendingRenames = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _dirtySpritePaths = new(StringComparer.OrdinalIgnoreCase);
    private volatile int _pendingFsEnumerate;
    private volatile int _pendingFullRebuild;
    private volatile int _pendingRecycleBinRefresh;
    private Point? _pendingExternalDropVirtualPt;
    private long _pendingDropExpireTick;

    // Type-ahead keyboard prefix search state (UI thread only)
    private string _typeAheadBuffer = string.Empty;
    private long _typeAheadLastTick;
    private bool _suppressRenameCommit;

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
            _gpu.CanvasCharInput += OnCanvasCharInput;
            _gpu.CanvasCaptureLost += OnCanvasCaptureLost;
            _gpu.CanvasFilesDropped += OnCanvasFilesDropped;
            _gpu.DeviceRecovered += OnGpuDeviceRecovered;
        }

        ReadIconSpacing();
    }

    private void OnGpuDeviceRecovered() => ForceRecaptureNativeLayer();

    private void ScheduleFsSync(int delayMs)
    {
        if (_disposed) return;
        Interlocked.Exchange(ref _pendingFsEnumerate, 1);
        try { _fsSyncDebounceTimer.Change(delayMs, Timeout.Infinite); } catch (ObjectDisposedException) { }
    }

    private void ScheduleSpriteRefreshOnly(int delayMs)
    {
        if (_disposed) return;
        try { _fsSyncDebounceTimer.Change(delayMs, Timeout.Infinite); } catch (ObjectDisposedException) { }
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
                bool fullRebuild = Interlocked.Exchange(ref _pendingFullRebuild, 0) != 0;
                bool doFsEnum = Interlocked.Exchange(ref _pendingFsEnumerate, 0) != 0;
                if (doFsEnum)
                {
                    SyncShellItemsFromDisk();
                }
                if (fullRebuild)
                {
                    RebuildAllUnifiedSprites();
                }
                else
                {
                    FlushDirtySpritePaths();
                }
            }
            catch (Exception ex)
            {
                DebugLogger.Log("Sync", $"STA sync error: {ex.Message}");
            }
        }
    }

    private static Vector4 Premult(float r, float g, float b, float a) => new(r * a, g * a, b * a, a);

    private void ReadIconSpacing()
    {
        // Timeout-guarded read-only query: never block UI thread if Explorer is busy.
        IntPtr res;
        Win32.SendMessageTimeout(_handles.ListView, Win32.LVM_GETITEMSPACING, IntPtr.Zero, IntPtr.Zero,
            Win32.SMTO_ABORTIFHUNG | Win32.SMTO_BLOCK, 120, out res);
        long spacing = res.ToInt64();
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

            bool listViewChanged = fresh.ListView != _handles.ListView;
            bool dpiChanged = fresh.Dpi != _handles.Dpi;
            bool changed =
                fresh.ScreenWidth != _handles.ScreenWidth ||
                fresh.ScreenHeight != _handles.ScreenHeight ||
                fresh.MonitorLeft != _handles.MonitorLeft ||
                fresh.MonitorTop != _handles.MonitorTop ||
                fresh.WorkWidth != _handles.WorkWidth ||
                fresh.WorkHeight != _handles.WorkHeight ||
                dpiChanged ||
                fresh.RefreshRateHz != _handles.RefreshRateHz ||
                listViewChanged;

            _handles = fresh;
            _gpu?.UpdateProgmanHandle(fresh.Progman);
            ReadIconSpacing();
            _cxDrag = Math.Max(4, Win32.GetSystemMetrics(Win32.SM_CXDRAG));
            _cyDrag = Math.Max(4, Win32.GetSystemMetrics(Win32.SM_CYDRAG));

            if (changed)
            {
                var cb = DesktopGpuRenderer.ComputeSafeCanvasBounds(fresh);
                _gpu?.Resize(cb.Width, cb.Height, cb.Left, cb.Top);
                _engine.UpdateScreenWidth(fresh.ScreenWidth, fresh.RefreshRateHz);
                if (listViewChanged && _phase == DesktopPhase.CanvasActive)
                {
                    _gpu?.ShowOverlay(fresh.Progman);
                    Win32.ShowWindow(fresh.DefView, Win32.SW_HIDE);
                }
                if (dpiChanged && _hasInitialized)
                {
                    ForceRecaptureNativeLayer();
                }
                else if (_phase == DesktopPhase.CanvasActive)
                {
                    // ResizeBuffers clears the swapchain backbuffer; force an immediate redraw so icons never blink blank.
                    FrameConductor.Active?.RequestRender();
                }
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
        ScheduleFsSync(150);
    }

    public bool InitializeOnStartup(out bool recoveredFromCrash)
    {
        recoveredFromCrash = false;

        lock (_nativeOpLock)
        {
            if (!EnsureAttached()) return false;

            // Always ensure native DefView/ListView are visible before initial sprite capture
            Win32.ShowWindow(_handles.DefView, Win32.SW_SHOWNA);
            Win32.ShowWindow(_handles.ListView, Win32.SW_SHOWNA);
            Win32.DwmFlush();

            if (StatePersistence.HasUncleanShutdownLock())
            {
                recoveredFromCrash = true;
                StatePersistence.ReleaseRunLock();
            }

            // 1. Read real desktop icon positions AND matching ShellItem (PIDL-bound) via official IFolderView COM.
            //    Pure zero-injection: if COM is unavailable we fail safely with native desktop visible (never OpenProcess).
            var rawIcons = ReadDesktopIconsViaCom(includeBounds: true);
            if (rawIcons == null)
            {
                DebugLogger.Log("Startup", "IFolderView COM unavailable; aborting canvas activation without hiding native DefView.");
                return false;
            }
            if (rawIcons.Count > 0)
            {
                int workOffX = _handles.WorkLeft - _handles.MonitorLeft;
                int workOffY = _handles.WorkTop - _handles.MonitorTop;
                _gridOriginX = rawIcons.Min(r => Math.Max(workOffX, workOffX + Math.Max(0, (r.X - workOffX) % _iconSpacingX)));
                _gridOriginY = rawIcons.Min(r => Math.Max(workOffY, workOffY + Math.Max(0, (r.Y - workOffY) % _iconSpacingY)));
                if (_gridOriginX > workOffX + 40) _gridOriginX = workOffX + 5;
                if (_gridOriginY > workOffY + 40) _gridOriginY = workOffY + 2;

                var withBounds = rawIcons.Where(r => r.HasBounds).ToList();
                if (withBounds.Count > 0)
                {
                    _medianBoundsOffsetX = withBounds.Select(r => r.BoundsLeft - r.X).OrderBy(v => v).ElementAt(withBounds.Count / 2);
                    _medianBoundsOffsetY = withBounds.Select(r => r.BoundsTop - r.Y).OrderBy(v => v).ElementAt(withBounds.Count / 2);
                    _medianBoundsWidth = withBounds.Select(r => r.BoundsRight - r.BoundsLeft).OrderBy(v => v).ElementAt(withBounds.Count / 2);
                    _medianBoundsHeight = withBounds.Select(r => r.BoundsBottom - r.BoundsTop).OrderBy(v => v).ElementAt(withBounds.Count / 2);
                }
            }

            // 2. Hidden shell namespace roots (for incremental sync filtering) — pairing itself comes 1:1 from IFolderView!
            var shellItems = DesktopShellService.EnumerateDesktopItems();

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
                // Exact 1:1 pairing from IFolderView PIDL -> no DisplayName queue mismatching (prevents opening/deleting wrong file!)
                DesktopShellItem? matchedShell = raw.ShellItem;
                string key = matchedShell?.Key ?? raw.Key;
                if (!usedKeys.Add(key))
                {
                    key = $"{key}#dup{raw.Index}";
                    usedKeys.Add(key);
                }

                int safeX = ClampToVisibleX(raw.X);
                int safeY = ClampToVisibleY(raw.Y);

                nativeSnapshot.Icons.Add(new SavedIconPoint { Key = key, X = safeX, Y = safeY });

                double vx = raw.X;
                int vy = raw.Y;
                if (savedMap.TryGetValue(key, out var sv) || (matchedShell != null && savedMap.TryGetValue(matchedShell.ParsingName, out sv)))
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

            // 4. Default (DesktopIconSizePx == 0): capture 100% genuine Win11 native pixel sprites via PrintWindow
            //    while DefView is still visible -> ZERO visual change when launching LooongWindow!
            //    Only use unified rendering when user explicitly zoomed icon size via Ctrl+Wheel / View menu.
            if (_gpu != null)
            {
                if (_settings.DesktopIconSizePx > 0)
                {
                    ApplyIconSizeMetrics(_settings.DesktopIconSizePx, resnapIcons: true);
                    RebuildAllUnifiedSprites();
                }
                else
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

                    GetDesktopIconMetrics(out int fallbackIconPx, out _, out _);
                    foreach (var ic in newList)
                    {
                        if (!_gpu.TryGetSprite(ic.Key, out var sp) || sp == null)
                        {
                            if (ic.ShellItem != null)
                            {
                                byte[]? bgra = DesktopShellService.RenderFallbackSpriteBgra(ic.ShellItem, ic.BoundsWidth, ic.BoundsHeight, _handles.Dpi, fallbackIconPx);
                                if (bgra != null)
                                {
                                    _gpu.UploadSpriteBgra(ic.Key, bgra, ic.BoundsWidth, ic.BoundsHeight);
                                    _gpu.TryGetSprite(ic.Key, out sp);
                                }
                            }
                        }
                        ic.CachedSprite = sp;
                    }
                }
            }

            // 5. Activate interactive 320Hz canvas seamlessly (zero flash!)
            if (_settings.Enabled && _gpu != null)
            {
                ActivateCanvasLocked();
            }

            StartDesktopWatchers();

            // Pre-warm Shell context menu extensions 3s after startup on background STA thread
            // so the user's first right-click opens quickly instead of stalling ~1s cold-loading extensions.
            Task.Delay(3000).ContinueWith(_ =>
            {
                if (!_disposed)
                {
                    DesktopShellService.QueueShellVerbOnStaThread(DesktopShellService.WarmupContextMenuExtensions);
                }
            });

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

        // Flip phase to CanvasActive and commit the initial frame synchronously BEFORE hiding native DefView
        // so FrameConductor never drops the wake-up frame and the desktop never flashes blank.
        _phase = DesktopPhase.CanvasActive;
        _gpu.ShowOverlay(_handles.Progman);
        RenderCurrentFrameInternal(_lastViewportX, allowDirect: true);
        Win32.DwmFlush();

        Win32.ShowWindow(_handles.DefView, Win32.SW_HIDE);

        DebugLogger.Telemetry.Phase = _phase.ToString();
        DebugLogger.Log("Canvas", $"Activated {_handles.RefreshRateHz}Hz interactive canvas ({_gpu.LastZOrderInfo})");
    }

    private void DeactivateCanvasLocked()
    {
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
        Interlocked.Exchange(ref _pendingFullRebuild, 1);
        ScheduleFsSync(10);
    }

    private void RebuildAllUnifiedSprites()
    {
        if (_disposed || _gpu == null) return;
        var sw = Stopwatch.StartNew();

        List<TrackedIcon> snapshot;
        lock (_stateLock)
        {
            snapshot = new List<TrackedIcon>(_icons);
        }

        _gpu.ClearAllSprites();
        GetDesktopIconMetrics(out int iconPx, out _, out _);
        uint dpi = _handles.Dpi > 0 ? _handles.Dpi : 96u;
        int rendered = 0;

        foreach (var ic in snapshot)
        {
            if (_disposed) return;
            if (ic.ShellItem == null) continue;
            byte[]? bgra = DesktopShellService.RenderFallbackSpriteBgra(ic.ShellItem, ic.BoundsWidth, ic.BoundsHeight, dpi, iconPx);
            if (bgra != null)
            {
                _gpu.UploadSpriteBgra(ic.Key, bgra, ic.BoundsWidth, ic.BoundsHeight);
                if (_gpu.TryGetSprite(ic.Key, out var sp))
                {
                    lock (_stateLock) ic.CachedSprite = sp;
                    rendered++;
                }
            }
        }

        sw.Stop();
        DebugLogger.Log("GPU", $"Unified sprite rebuild: {rendered}/{snapshot.Count} icons (size={iconPx}px) in {sw.Elapsed.TotalMilliseconds:F1}ms");

        if (_phase == DesktopPhase.CanvasActive)
        {
            RenderCurrentFrameInternal(_engine.CurrentViewportX);
        }
    }

    private void FlushDirtySpritePaths()
    {
        if (_disposed || _gpu == null) return;
        bool refreshRecycleBin = Interlocked.Exchange(ref _pendingRecycleBinRefresh, 0) != 0;
        if (_dirtySpritePaths.IsEmpty && !refreshRecycleBin) return;

        var toRefresh = new List<TrackedIcon>();
        var keys = _dirtySpritePaths.Keys.ToList();
        foreach (var p in keys) _dirtySpritePaths.TryRemove(p, out _);

        lock (_stateLock)
        {
            foreach (var p in keys)
            {
                if (_iconsByKey.TryGetValue(p, out var ic)) toRefresh.Add(ic);
            }
            if (refreshRecycleBin)
            {
                foreach (var ic in _icons)
                {
                    if (ic.ShellItem?.IsRecycleBin == true && !toRefresh.Contains(ic))
                    {
                        toRefresh.Add(ic);
                    }
                }
            }
        }

        if (toRefresh.Count == 0) return;
        foreach (var ic in toRefresh)
        {
            if (_disposed) return;
            RenderAndUploadIconSprite(ic);
        }
        if (_phase == DesktopPhase.CanvasActive)
        {
            RenderCurrentFrameInternal(_engine.CurrentViewportX);
        }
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

        // Ctrl + MouseWheel zooms desktop icon size just like native Windows Explorer!
        if ((Control.ModifierKeys & Keys.Control) != 0)
        {
            GetDesktopIconMetrics(out int curPx, out _, out _);
            int step = delta > 0 ? 10 : -10;
            int nextPx = Math.Clamp(curPx + step, 32, 144);
            if (nextPx != curPx)
            {
                SetDesktopIconSizePx(nextPx, debounceMs: 90);
            }
            return;
        }

        _engine.AddWheelImpulse(delta);
    }

    private void OnCanvasMouseDown(Point pt, bool isRight)
    {
        if (_disposed || _phase != DesktopPhase.CanvasActive) return;
        CloseRenameBox();
        if (_gpu != null) Win32.SetFocus(_gpu.OverlayHandle);

        var hit = HitTestIconAtScreenPoint(pt);
        bool ctrl = (Control.ModifierKeys & Keys.Control) != 0;

        if (isRight)
        {
            if (_pointerMode != PointerMode.None)
            {
                _edgeScrollTimer.Stop();
                lock (_stateLock)
                {
                    _pointerMode = PointerMode.None;
                    _dropTargetKey = null;
                }
                _externalHoverStartTick = 0;
                Win32.ReleaseCapture();
            }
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
        lock (_stateLock)
        {
            _pressPt = pt;
            _currentPt = pt;
            _dragStartViewportX = _engine.CurrentViewportX;
        }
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
                _pointerMode = PointerMode.PendingIconDrag;
            }
            Win32.SetCapture(_gpu!.OverlayHandle);
        }
        else
        {
            lock (_stateLock)
            {
                if (!ctrl) _selectedKeys.Clear();
                _pointerMode = PointerMode.Marquee;
            }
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
            // Launch on dedicated STA message-pump thread (not MTA Task.Run) so DDE/COM shell verbs work reliably.
            IntPtr owner = _gpu?.OverlayHandle ?? IntPtr.Zero;
            DesktopShellService.QueueShellVerbOnStaThread(() => DesktopShellService.OpenItem(shellItem, owner));
        }
    }

    private void OnCanvasKeyDown(Keys key)
    {
        if (_disposed || _phase != DesktopPhase.CanvasActive) return;
        bool alt = (key & Keys.Alt) != 0 || (Control.ModifierKeys & Keys.Alt) != 0;
        Keys keyCode = key & Keys.KeyCode;
        bool ctrl = (Control.ModifierKeys & Keys.Control) != 0;
        bool shift = (Control.ModifierKeys & Keys.Shift) != 0;

        if (keyCode == Keys.Escape)
        {
            bool hadCapture = _pointerMode != PointerMode.None;
            _edgeScrollTimer.Stop();
            _typeAheadBuffer = string.Empty;
            lock (_stateLock)
            {
                _pointerMode = PointerMode.None;
                _dropTargetKey = null;
                _selectedKeys.Clear();
            }
            if (hadCapture) Win32.ReleaseCapture();
            RenderCurrentFrameInternal(_engine.CurrentViewportX);
            return;
        }

        if (keyCode == Keys.F5)
        {
            RefreshDesktopAsync();
            return;
        }

        if (!string.IsNullOrWhiteSpace(_settings.QuickSearchHotkey) &&
            HotkeyHelper.TryParse(_settings.QuickSearchHotkey, out uint qsMods, out uint qsVk))
        {
            uint curMods = (ctrl ? Win32.MOD_CONTROL : 0u) | (alt ? Win32.MOD_ALT : 0u) | (shift ? Win32.MOD_SHIFT : 0u);
            if (curMods == (qsMods & (Win32.MOD_CONTROL | Win32.MOD_ALT | Win32.MOD_SHIFT)) && (uint)keyCode == qsVk)
            {
                ShowQuickSearchOverlay();
                return;
            }
        }

        if (_settings.EnableSlashQuickSearch && !ctrl && !alt && !shift && keyCode == Keys.OemQuestion)
        {
            ShowQuickSearchOverlay();
            return;
        }

        if (_settings.ScreenJumpModifierKey != ScrollModifierKey.None && keyCode >= Keys.D1 && keyCode <= Keys.D9)
        {
            bool modMatch = _settings.ScreenJumpModifierKey switch
            {
                ScrollModifierKey.Alt => alt && !ctrl && !shift,
                ScrollModifierKey.Ctrl => ctrl && !alt && !shift,
                ScrollModifierKey.Shift => shift && !ctrl && !alt,
                _ => false
            };
            if (modMatch)
            {
                JumpToScreenIndex(keyCode - Keys.D1);
                return;
            }
        }

        if (ctrl && keyCode == Keys.A)
        {
            lock (_stateLock)
            {
                foreach (var ic in _icons) _selectedKeys.Add(ic.Key);
            }
            RenderCurrentFrameInternal(_engine.CurrentViewportX);
            return;
        }

        if (ctrl && keyCode == Keys.V)
        {
            // Land pasted files neatly on the currently visible viewport instead of off-screen at col 0
            lock (_stateLock)
            {
                int workOffX = _handles.WorkLeft - _handles.MonitorLeft;
                int workOffY = _handles.WorkTop - _handles.MonitorTop;
                _pendingExternalDropVirtualPt = new Point(
                    (int)Math.Round(_engine.ScreenToVirtualX(workOffX + _gridOriginX)),
                    workOffY + _gridOriginY);
                _pendingDropExpireTick = Environment.TickCount64 + 6000;
            }
            DesktopShellService.InvokeBackgroundVerb(_gpu!.OverlayHandle, "paste");
            return;
        }

        {
            uint curMods = (ctrl ? Win32.MOD_CONTROL : 0u) | (alt ? Win32.MOD_ALT : 0u) | (shift ? Win32.MOD_SHIFT : 0u);
            if (!string.IsNullOrWhiteSpace(_settings.ScreenStepLeftHotkey) &&
                HotkeyHelper.TryParse(_settings.ScreenStepLeftHotkey, out uint slMods, out uint slVk, allowSingleKey: true) &&
                curMods == (slMods & (Win32.MOD_CONTROL | Win32.MOD_ALT | Win32.MOD_SHIFT)) &&
                (uint)keyCode == slVk)
            {
                StepScreenByDelta(-1);
                return;
            }
            if (!string.IsNullOrWhiteSpace(_settings.ScreenStepRightHotkey) &&
                HotkeyHelper.TryParse(_settings.ScreenStepRightHotkey, out uint srMods, out uint srVk, allowSingleKey: true) &&
                curMods == (srMods & (Win32.MOD_CONTROL | Win32.MOD_ALT | Win32.MOD_SHIFT)) &&
                (uint)keyCode == srVk)
            {
                StepScreenByDelta(1);
                return;
            }
        }

        if (keyCode is Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.Home or Keys.End)
        {
            NavigateSelectionByKey(keyCode);
            return;
        }

        var selected = GetSelectedIconsSnapshot();
        if (selected.Count == 0) return;

        if (alt && keyCode == Keys.Enter)
        {
            var items = selected.Where(i => i.ShellItem != null).Select(i => i.ShellItem!).ToList();
            if (items.Count > 0)
            {
                DesktopShellService.InvokeItemVerb(_gpu!.OverlayHandle, items, "properties");
            }
            return;
        }

        if (keyCode == Keys.Enter)
        {
            foreach (var ic in selected)
            {
                if (ic.ShellItem != null)
                {
                    var si = ic.ShellItem;
                    IntPtr owner = _gpu?.OverlayHandle ?? IntPtr.Zero;
                    DesktopShellService.QueueShellVerbOnStaThread(() => DesktopShellService.OpenItem(si, owner));
                }
            }
        }
        else if (keyCode == Keys.F2 && selected.Count == 1)
        {
            BeginInlineRename(selected[0]);
        }
        else if (keyCode == Keys.Delete)
        {
            var items = selected.Where(i => i.ShellItem != null).Select(i => i.ShellItem!).ToList();
            if (items.Count > 0)
            {
                if (DesktopShellService.DeleteItems(_gpu!.OverlayHandle, items, permanent: shift))
                {
                    Interlocked.Exchange(ref _pendingRecycleBinRefresh, 1);
                    ScheduleSpriteRefreshOnly(350);
                }
            }
        }
        else if (ctrl && keyCode == Keys.C)
        {
            var items = selected.Where(i => i.ShellItem != null).Select(i => i.ShellItem!).ToList();
            DesktopShellService.InvokeItemVerb(_gpu!.OverlayHandle, items, "copy");
        }
        else if (ctrl && keyCode == Keys.X)
        {
            var items = selected.Where(i => i.ShellItem != null).Select(i => i.ShellItem!).ToList();
            DesktopShellService.InvokeItemVerb(_gpu!.OverlayHandle, items, "cut");
        }
    }

    private void OnCanvasCharInput(char ch)
    {
        if (_disposed || _phase != DesktopPhase.CanvasActive || _renameForm != null) return;
        if ((Control.ModifierKeys & (Keys.Control | Keys.Alt)) != 0) return;
        if (_settings.EnableSlashQuickSearch && ch == '/') return; // Handled by QuickSearchOverlay in OnCanvasKeyDown
        if (char.IsWhiteSpace(ch) && string.IsNullOrEmpty(_typeAheadBuffer)) return;

        long now = Environment.TickCount64;
        bool expired = (now - _typeAheadLastTick) > 900;
        _typeAheadLastTick = now;

        bool repeatSingle = !expired && _typeAheadBuffer.Length == 1 &&
            char.ToUpperInvariant(_typeAheadBuffer[0]) == char.ToUpperInvariant(ch);
        string query = (expired || repeatSingle) ? ch.ToString() : (_typeAheadBuffer + ch);
        _typeAheadBuffer = query;

        TrackedIcon? match = null;
        lock (_stateLock)
        {
            if (_icons.Count == 0) return;
            var matches = _icons
                .Where(ic => ic.DisplayName.StartsWith(query, StringComparison.CurrentCultureIgnoreCase))
                .OrderBy(ic => ic.VirtualX)
                .ThenBy(ic => ic.VirtualY)
                .ToList();
            if (matches.Count == 0) return;

            if (repeatSingle && _selectedKeys.Count == 1)
            {
                string curKey = _selectedKeys.First();
                int idx = matches.FindIndex(m => string.Equals(m.Key, curKey, StringComparison.OrdinalIgnoreCase));
                match = matches[(idx + 1) % matches.Count];
            }
            else
            {
                match = matches[0];
            }

            _selectedKeys.Clear();
            _selectedKeys.Add(match.Key);
        }

        if (match != null)
        {
            EnsureIconVisible(match);
            RenderCurrentFrameInternal(_engine.CurrentViewportX);
        }
    }

    private void NavigateSelectionByKey(Keys key)
    {
        TrackedIcon? next = null;
        double vp = _engine.CurrentViewportX;

        lock (_stateLock)
        {
            if (_icons.Count == 0) return;

            if (key == Keys.Home)
            {
                next = _icons.OrderBy(i => i.VirtualX).ThenBy(i => i.VirtualY).First();
            }
            else if (key == Keys.End)
            {
                next = _icons.OrderByDescending(i => i.VirtualX).ThenByDescending(i => i.VirtualY).First();
            }
            else
            {
                TrackedIcon? current = null;
                if (_selectedKeys.Count > 0)
                {
                    string firstKey = _selectedKeys.First();
                    _iconsByKey.TryGetValue(firstKey, out current);
                }

                if (current == null)
                {
                    // Pick top-leftmost visible icon on current screen
                    next = _icons
                        .Select(ic => (Icon: ic, ScreenX: _engine.VirtualToScreenX(ic.VirtualX + ic.BoundsWidth * 0.5, vp)))
                        .Where(x => x.ScreenX >= 0 && x.ScreenX <= _handles.ScreenWidth)
                        .OrderBy(x => x.ScreenX)
                        .ThenBy(x => x.Icon.VirtualY)
                        .Select(x => x.Icon)
                        .FirstOrDefault() ?? _icons[0];
                }
                else
                {
                    double bestScore = double.MaxValue;
                    int totalW = _engine.TotalWidth;
                    bool wrap = _settings.BoundaryMode == BoundaryMode.WrapAround;

                    foreach (var cand in _icons)
                    {
                        if (ReferenceEquals(cand, current)) continue;
                        double dx = wrap
                            ? VirtualSpaceEngine.WrapSigned(cand.VirtualX - current.VirtualX, totalW)
                            : (cand.VirtualX - current.VirtualX);
                        double dy = cand.VirtualY - current.VirtualY;

                        bool inDir = key switch
                        {
                            Keys.Right => dx > _iconSpacingX * 0.35,
                            Keys.Left => dx < -_iconSpacingX * 0.35,
                            Keys.Down => dy > _iconSpacingY * 0.35,
                            Keys.Up => dy < -_iconSpacingY * 0.35,
                            _ => false
                        };
                        if (!inDir) continue;

                        double primary = (key is Keys.Left or Keys.Right) ? Math.Abs(dx) : Math.Abs(dy);
                        double ortho = (key is Keys.Left or Keys.Right) ? Math.Abs(dy) : Math.Abs(dx);
                        double score = primary + ortho * 3.0;
                        if (score < bestScore)
                        {
                            bestScore = score;
                            next = cand;
                        }
                    }
                }
            }

            if (next != null)
            {
                _selectedKeys.Clear();
                _selectedKeys.Add(next.Key);
            }
        }

        if (next != null)
        {
            EnsureIconVisible(next);
            RenderCurrentFrameInternal(_engine.CurrentViewportX);
        }
    }

    private void EnsureIconVisible(TrackedIcon icon)
    {
        double vp = _engine.CurrentViewportX;
        double screenLeft = _engine.VirtualToScreenX(icon.VirtualX + icon.ItemBoundsOffsetX + icon.BoundsWidth * 0.5, vp) - icon.BoundsWidth * 0.5;
        if (screenLeft >= 0 && screenLeft + icon.BoundsWidth <= _handles.ScreenWidth) return;

        double targetVp = icon.VirtualX - _handles.ScreenWidth * 0.35;
        if (_settings.BoundaryMode == BoundaryMode.WrapAround)
        {
            targetVp = VirtualSpaceEngine.WrapPositive(targetVp, _engine.TotalWidth);
            _engine.ScrollTo(targetVp, easeOutDurationMs: 280);
        }
        else
        {
            double maxScroll = Math.Max(0.0, _engine.TotalWidth - _handles.ScreenWidth);
            _engine.ScrollTo(Math.Clamp(targetVp, 0.0, maxScroll), easeOutDurationMs: 280);
        }
    }

    public void JumpToScreenIndex(int zeroBasedScreenIndex)
    {
        int mult = Math.Max(1, _settings.ScreenMultiplier);
        if (zeroBasedScreenIndex < 0 || zeroBasedScreenIndex >= mult) return;
        double targetVp = zeroBasedScreenIndex * (double)_handles.ScreenWidth;
        if (_settings.BoundaryMode == BoundaryMode.WrapAround)
        {
            double total = Math.Max(1.0, _engine.TotalWidth);
            _engine.ScrollTo(VirtualSpaceEngine.WrapPositive(targetVp, total), easeOutDurationMs: 280);
        }
        else
        {
            double maxScroll = Math.Max(0.0, _engine.TotalWidth - _handles.ScreenWidth);
            _engine.ScrollTo(Math.Clamp(targetVp, 0.0, maxScroll), easeOutDurationMs: 280);
        }
    }

    public void StepScreenByDelta(int screenDelta)
    {
        if (screenDelta == 0) return;
        int screenW = Math.Max(1, _handles.ScreenWidth);
        double curTarget = _engine.TargetViewportX;
        int curScreen = (int)Math.Round(curTarget / screenW);
        double nextVp = (curScreen + screenDelta) * (double)screenW;
        if (_settings.BoundaryMode == BoundaryMode.WrapAround)
        {
            double total = Math.Max(1.0, _engine.TotalWidth);
            _engine.ScrollTo(VirtualSpaceEngine.WrapPositive(nextVp, total), easeOutDurationMs: 280);
        }
        else
        {
            double maxScroll = Math.Max(0.0, _engine.TotalWidth - screenW);
            _engine.ScrollTo(Math.Clamp(nextVp, 0.0, maxScroll), easeOutDurationMs: 280);
        }
    }

    public void ShowQuickSearchOverlay()
    {
        if (_disposed || _phase != DesktopPhase.CanvasActive) return;
        CloseRenameBox();
        if (_quickSearch != null && !_quickSearch.IsDisposed)
        {
            _quickSearch.Activate();
            return;
        }

        List<QuickSearchOverlay.SearchEntry> entries;
        int screenW = Math.Max(1, _handles.ScreenWidth);
        int totalW = Math.Max(screenW, _engine.TotalWidth);
        lock (_stateLock)
        {
            entries = _icons
                .Select(ic =>
                {
                    double vx = _settings.BoundaryMode == BoundaryMode.WrapAround
                        ? VirtualSpaceEngine.WrapPositive(ic.VirtualX, totalW)
                        : Math.Max(0, ic.VirtualX);
                    int screenNum = Math.Clamp((int)(vx / screenW) + 1, 1, Math.Max(1, _settings.ScreenMultiplier));
                    return new QuickSearchOverlay.SearchEntry(ic.Key, ic.DisplayName, screenNum);
                })
                .OrderBy(e => e.ScreenNumber)
                .ThenBy(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        Win32.GetCursorPos(out var cursorPt);
        var monBounds = new Rectangle(_handles.WorkLeft, _handles.WorkTop, _handles.WorkWidth, _handles.WorkHeight);
        var overlay = new QuickSearchOverlay(
            entries,
            monBounds,
            new Point(cursorPt.X, cursorPt.Y),
            _handles.Dpi > 0 ? _handles.Dpi : 96u,
            (key, locateOnly) =>
            {
                TrackedIcon? target = null;
                lock (_stateLock)
                {
                    if (_iconsByKey.TryGetValue(key, out target))
                    {
                        _selectedKeys.Clear();
                        _selectedKeys.Add(target.Key);
                    }
                }
                if (target != null)
                {
                    if (locateOnly)
                    {
                        EnsureIconVisible(target);
                        RenderCurrentFrameInternal(_engine.CurrentViewportX);
                    }
                    else if (target.ShellItem != null)
                    {
                        // Open right in place on the current screen without jumping back to home screen!
                        var si = target.ShellItem;
                        IntPtr owner = _gpu?.OverlayHandle ?? IntPtr.Zero;
                        DesktopShellService.QueueShellVerbOnStaThread(() => DesktopShellService.OpenItem(si, owner));
                    }
                }
            });
        overlay.FormClosed += (_, _) =>
        {
            if (ReferenceEquals(_quickSearch, overlay)) _quickSearch = null;
            overlay.Dispose();
        };
        _quickSearch = overlay;
        overlay.Show();
    }

    public void RefreshDesktopAsync()
    {
        if (_disposed || !_hasInitialized || _gpu == null) return;
        // Preserve 100% native PrintWindow sprites when at default size; only do full unified rebuild if user zoomed icons.
        if (_settings.DesktopIconSizePx > 0)
        {
            Interlocked.Exchange(ref _pendingFullRebuild, 1);
        }
        Interlocked.Exchange(ref _pendingRecycleBinRefresh, 1);
        ScheduleFsSync(10);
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

        // If external files were dropped directly onto a folder or Recycle Bin icon, route to that target!
        var hitTarget = HitTestIconAtScreenPoint(dropPt);
        if (hitTarget?.ShellItem != null)
        {
            if (hitTarget.ShellItem.IsFolder && !string.IsNullOrEmpty(hitTarget.ShellItem.FullPath))
            {
                DebugLogger.Log("DropIn", $"External drop of {files.Length} file(s) into folder '{hitTarget.DisplayName}' copy={copy}");
                DesktopShellService.MoveOrCopyFilesToFolder(_gpu!.OverlayHandle, files, hitTarget.ShellItem.FullPath, copy);
                return;
            }
            if (hitTarget.ShellItem.IsRecycleBin && !copy)
            {
                var delItems = files.Where(f => !string.IsNullOrEmpty(f))
                    .Select(f => new DesktopShellItem { FullPath = f }).ToList();
                if (delItems.Count > 0)
                {
                    DebugLogger.Log("DropIn", $"External drop of {delItems.Count} file(s) into Recycle Bin");
                    if (DesktopShellService.DeleteItems(_gpu!.OverlayHandle, delItems, permanent: false))
                    {
                        Interlocked.Exchange(ref _pendingRecycleBinRefresh, 1);
                        ScheduleSpriteRefreshOnly(350);
                    }
                    return;
                }
            }
        }

        string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

        // Remember where user dropped so FileSystemWatcher places the new icons right here!
        lock (_stateLock)
        {
            _pendingExternalDropVirtualPt = new Point((int)Math.Round(_engine.ScreenToVirtualX(dropPt.X)), dropPt.Y);
            _pendingDropExpireTick = Environment.TickCount64 + 3000;
        }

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
        else if (_currentPt.X > _handles.WorkWidth - EdgeScrollZonePx)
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
        // TrackPopupMenuEx / CMINVOKECOMMANDINFOEX require screen coordinates (convert from canvas client coordinates).
        var screenPt = new Point(pt.X + _handles.MonitorLeft, pt.Y + _handles.MonitorTop);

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
                    screenPt,
                    onRenameRequested: () => BeginInlineRename(renameTarget),
                    installMenuMsgHook: hook => _gpu.InstallMenuMessageHook(hook));
                return;
            }
        }

        // Empty desktop -> native Windows Desktop background context menu with working View / Sort / Refresh!
        lock (_stateLock)
        {
            _pendingExternalDropVirtualPt = new Point((int)Math.Round(_engine.ScreenToVirtualX(pt.X)), pt.Y);
            _pendingDropExpireTick = Environment.TickCount64 + 60000;
        }
        var canvasMenu = new DesktopShellService.BackgroundMenuCallbacks(
            IsChinese: !string.Equals(_settings.UiLanguage, "en", StringComparison.OrdinalIgnoreCase),
            CurrentSizePreset: GetCurrentIconSizePreset(),
            OnSetIconSize: SetDesktopIconSizePreset,
            OnSort: SortDesktopIcons,
            OnRefresh: RefreshDesktopAsync);
        DesktopShellService.ShowBackgroundContextMenu(
            _gpu.OverlayHandle,
            screenPt,
            installMenuMsgHook: hook => _gpu.InstallMenuMessageHook(hook),
            canvasMenu: canvasMenu);
        // Reset 8s creation window AFTER menu closes so lingering in submenu never expires the target spot!
        lock (_stateLock) _pendingDropExpireTick = Environment.TickCount64 + 8000;
    }

    private DesktopShellService.DesktopIconSizePreset GetCurrentIconSizePreset()
    {
        uint dpi = _handles.Dpi > 0 ? _handles.Dpi : 96u;
        GetDesktopIconMetrics(out int px, out _, out _);
        int smallThreshold = (int)Math.Round(50.0 * dpi / 96.0);
        int largeThreshold = (int)Math.Round(80.0 * dpi / 96.0);
        if (px <= smallThreshold) return DesktopShellService.DesktopIconSizePreset.Small;
        if (px >= largeThreshold) return DesktopShellService.DesktopIconSizePreset.Large;
        return DesktopShellService.DesktopIconSizePreset.Medium;
    }

    private void SetDesktopIconSizePreset(DesktopShellService.DesktopIconSizePreset preset)
    {
        uint dpi = _handles.Dpi > 0 ? _handles.Dpi : 96u;
        if (preset == DesktopShellService.DesktopIconSizePreset.Medium)
        {
            // Reset to native system default icon size & preserve exact native ListView grid spacing
            _settings.DesktopIconSizePx = 0;
            _settings.Save();
            ReadIconSpacing();
            int nativeSpacingX = _iconSpacingX;
            int nativeSpacingY = _iconSpacingY;
            int nativePx = DesktopShellService.LastQueriedDesktopIconSizePx > 0
                ? DesktopShellService.LastQueriedDesktopIconSizePx
                : (int)Math.Round(64.0 * dpi / 96.0);
            ApplyIconSizeMetrics(nativePx, resnapIcons: true, keepNativeSpacing: (nativeSpacingX, nativeSpacingY));
            SaveVirtualLayoutSnapshot();
            Interlocked.Exchange(ref _pendingFullRebuild, 1);
            ScheduleSpriteRefreshOnly(10);
            return;
        }
        int targetPx = preset == DesktopShellService.DesktopIconSizePreset.Small
            ? (int)Math.Round(36.0 * dpi / 96.0)
            : (int)Math.Round(96.0 * dpi / 96.0);
        SetDesktopIconSizePx(targetPx, debounceMs: 10);
    }

    private void SetDesktopIconSizePx(int iconPx, int debounceMs)
    {
        iconPx = Math.Clamp(iconPx, 32, 144);
        _settings.DesktopIconSizePx = iconPx;
        _settings.Save();
        ApplyIconSizeMetrics(iconPx, resnapIcons: true);
        SaveVirtualLayoutSnapshot();
        Interlocked.Exchange(ref _pendingFullRebuild, 1);
        ScheduleSpriteRefreshOnly(debounceMs);
    }

    private void ApplyIconSizeMetrics(int iconPx, bool resnapIcons, (int X, int Y)? keepNativeSpacing = null)
    {
        uint dpi = _handles.Dpi > 0 ? _handles.Dpi : 96u;
        int padW = (int)Math.Round(24.0 * dpi / 96.0);
        int textAreaH = (int)Math.Round(50.0 * dpi / 96.0);
        int cellW = Math.Max(68, iconPx + padW);
        int cellH = Math.Max(84, iconPx + textAreaH);
        int spacingX = keepNativeSpacing is { X: > 20 } ns ? ns.X : Math.Max(cellW, (int)Math.Round(cellW * 1.04));
        int spacingY = keepNativeSpacing is { Y: > 20 } nsY ? nsY.Y : Math.Max(cellH + 10, (int)Math.Round(cellH * 1.08));

        lock (_stateLock)
        {
            int oldSpacingX = Math.Max(48, _iconSpacingX);
            int oldSpacingY = Math.Max(48, _iconSpacingY);
            _desktopIconSizePx = iconPx;
            _medianBoundsWidth = cellW;
            _medianBoundsHeight = cellH;
            _iconSpacingX = spacingX;
            _iconSpacingY = spacingY;

            var occupied = resnapIcons ? new HashSet<(int col, int row)>() : null;
            foreach (var ic in _icons)
            {
                ic.BoundsWidth = cellW;
                ic.BoundsHeight = cellH;
                if (occupied != null)
                {
                    int col = (int)Math.Round((ic.VirtualX - _gridOriginX) / oldSpacingX);
                    int row = (int)Math.Round((ic.VirtualY - _gridOriginY) / (double)oldSpacingY);
                    (col, row) = FindNearestFreeCell(col, row, occupied);
                    occupied.Add((col, row));

                    double vx = _gridOriginX + col * _iconSpacingX;
                    if (_settings.BoundaryMode == BoundaryMode.WrapAround)
                    {
                        vx = VirtualSpaceEngine.WrapPositive(vx, _engine.TotalWidth);
                    }
                    ic.VirtualX = vx;
                    ic.VirtualY = ClampToVisibleY(_gridOriginY + row * _iconSpacingY);
                }
            }
        }
    }

    public void SortDesktopIcons(DesktopShellService.DesktopSortMode mode)
    {
        lock (_stateLock)
        {
            if (_icons.Count == 0) return;

            var metadata = new Dictionary<TrackedIcon, (bool IsSpecial, bool IsFolder, DateTime ModifiedUtc, string Ext, long Size)>(_icons.Count);
            foreach (var ic in _icons)
            {
                string? path = ic.ShellItem?.FullPath;
                bool isSpecial = string.IsNullOrEmpty(path);
                bool isFolder = ic.ShellItem?.IsFolder == true;
                DateTime mod = DateTime.MinValue;
                string ext = string.Empty;
                long size = 0;

                if (!isSpecial && path != null)
                {
                    try
                    {
                        if (isFolder)
                        {
                            mod = Directory.GetLastWriteTimeUtc(path);
                        }
                        else if (File.Exists(path))
                        {
                            var fi = new FileInfo(path);
                            mod = fi.LastWriteTimeUtc;
                            ext = fi.Extension;
                            size = fi.Length;
                        }
                    }
                    catch { }
                }
                metadata[ic] = (isSpecial, isFolder, mod, ext, size);
            }

            IOrderedEnumerable<TrackedIcon> ordered = _icons
                .OrderByDescending(i => metadata[i].IsSpecial)
                .ThenByDescending(i => metadata[i].IsFolder);

            ordered = mode switch
            {
                DesktopShellService.DesktopSortMode.DateModified => ordered
                    .ThenByDescending(i => metadata[i].ModifiedUtc)
                    .ThenBy(i => i.DisplayName, StringComparer.CurrentCultureIgnoreCase),
                DesktopShellService.DesktopSortMode.ItemType => ordered
                    .ThenBy(i => metadata[i].Ext, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(i => i.DisplayName, StringComparer.CurrentCultureIgnoreCase),
                DesktopShellService.DesktopSortMode.Size => ordered
                    .ThenByDescending(i => metadata[i].Size)
                    .ThenBy(i => i.DisplayName, StringComparer.CurrentCultureIgnoreCase),
                _ => ordered.ThenBy(i => i.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            };

            var sorted = ordered.ToList();
            int workBottomLocal = (_handles.WorkTop - _handles.MonitorTop) + _handles.WorkHeight;
            int maxRows = Math.Max(1, (workBottomLocal - _gridOriginY) / _iconSpacingY);
            int totalCols = Math.Max(1, _engine.TotalWidth / _iconSpacingX);

            int col = 0, row = 0;
            foreach (var ic in sorted)
            {
                int safeCol = _settings.BoundaryMode == BoundaryMode.WrapAround
                    ? (col % totalCols)
                    : Math.Min(col, totalCols - 1);
                double vx = _gridOriginX + safeCol * _iconSpacingX;
                if (_settings.BoundaryMode == BoundaryMode.WrapAround)
                {
                    vx = VirtualSpaceEngine.WrapPositive(vx, _engine.TotalWidth);
                }
                ic.VirtualX = vx;
                ic.VirtualY = ClampToVisibleY(_gridOriginY + row * _iconSpacingY);

                row++;
                if (row >= maxRows)
                {
                    row = 0;
                    col++;
                }
            }
        }

        SaveVirtualLayoutSnapshot();
        if (_phase == DesktopPhase.CanvasActive)
        {
            RenderCurrentFrameInternal(_engine.CurrentViewportX);
        }
        DebugLogger.Log("Sort", $"Sorted {_icons.Count} desktop icons by {mode}");
    }

    private void GetDesktopIconMetrics(out int iconSizePx, out int topPad, out int textTopRel)
    {
        uint dpi = _handles.Dpi > 0 ? _handles.Dpi : 96u;
        int cellW = Math.Max(48, _medianBoundsWidth > 0 ? _medianBoundsWidth : _iconSpacingX);
        // Priority: user override (_settings.DesktopIconSizePx) -> native Explorer size -> DPI default.
        // IFolderView2::GetViewModeAndIconSize already returns physical pixels (Explorer is PerMonitorV2-aware).
        int queriedPx = DesktopShellService.LastQueriedDesktopIconSizePx;
        int computedPx = _settings.DesktopIconSizePx > 0
            ? _settings.DesktopIconSizePx
            : (queriedPx > 0
                ? queriedPx
                : (_desktopIconSizePx > 0 ? _desktopIconSizePx : (int)Math.Round(48.0 * dpi / 96.0)));
        iconSizePx = Math.Clamp(computedPx, 24, Math.Min(256, Math.Max(24, cellW - 4)));
        _desktopIconSizePx = iconSizePx;
        topPad = Math.Max(2, (int)Math.Round(3.0 * dpi / 96.0));
        int labelGap = Math.Max(3, (int)Math.Round(4.0 * dpi / 96.0));
        textTopRel = topPad + iconSizePx + labelGap;
    }

    private void BeginInlineRename(TrackedIcon icon)
    {
        if (icon.ShellItem == null || _gpu == null) return;
        CloseRenameBox();

        uint dpi = _handles.Dpi > 0 ? _handles.Dpi : 96u;
        GetDesktopIconMetrics(out _, out _, out int textTopRel);

        double vp = _engine.CurrentViewportX;
        int cellLeft = (int)Math.Round(_engine.VirtualToScreenX(icon.VirtualX + icon.ItemBoundsOffsetX + icon.BoundsWidth * 0.5, vp) - icon.BoundsWidth * 0.5) + _handles.MonitorLeft;
        int cellTop = icon.VirtualY + icon.ItemBoundsOffsetY + _handles.MonitorTop;
        int cellCenterX = cellLeft + icon.BoundsWidth / 2;

        // Hide the underlying sprite label while editing so the old text never peeks out around/under the edit box!
        lock (_stateLock) _renamingKey = icon.Key;
        if (_phase == DesktopPhase.CanvasActive)
        {
            RenderCurrentFrameInternal(vp);
        }

        _renameFont?.Dispose();
        float fontPx = (float)(12.0 * dpi / 96.0);
        _renameFont = new Font(DesktopShellService.GetDesktopIconTitleFontName(dpi), fontPx, FontStyle.Regular, GraphicsUnit.Pixel);
        var tb = new TextBox
        {
            Text = icon.ShellItem.EditingName,
            BorderStyle = BorderStyle.None,
            BackColor = Color.White,
            ForeColor = Color.Black,
            Multiline = true,
            WordWrap = true,
            AcceptsReturn = false,
            TextAlign = HorizontalAlignment.Center,
            Font = _renameFont,
            Dock = DockStyle.Fill,
            Margin = Padding.Empty
        };

        long openTick = Environment.TickCount64;
        bool committed = false;
        void Commit(bool save)
        {
            if (committed) return;
            committed = true;
            if (_suppressRenameCommit) save = false;
            string newText = tb.Text.Replace("\r", "").Replace("\n", "").Trim();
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
                    RenderAndUploadIconSprite(icon);
                    SaveVirtualLayoutSnapshot();
                    if (_phase == DesktopPhase.CanvasActive)
                    {
                        RenderCurrentFrameInternal(_engine.CurrentViewportX);
                    }
                }
            }
        }

        var form = new Form
        {
            FormBorderStyle = FormBorderStyle.None,
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual,
            TopMost = true,
            AutoScaleMode = AutoScaleMode.None,
            BackColor = Color.FromArgb(68, 68, 68), // Crisp 1px native Explorer dark gray frame around white edit box
            Margin = Padding.Empty,
            Padding = new Padding(1)
        };
        // Force handle creation BEFORE sizing so PerMonitorV2 never scales Bounds by 1.25x.
        IntPtr handle = form.Handle;
        form.Controls.Add(tb);

        var hwndTopMost = new IntPtr(-1);
        int maxBoxW = Math.Clamp(Math.Max(icon.BoundsWidth + 16, 110), 96, Math.Max(110, _handles.WorkWidth - 8));
        int minBoxW = Math.Max(46, (int)Math.Round(42.0 * dpi / 96.0));
        int singleLineH = Math.Max(18, TextRenderer.MeasureText("Ag", _renameFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding).Height + 4);

        void UpdateRenameBoxBounds(bool showWindow)
        {
            if (form.IsDisposed) return;
            string txt = string.IsNullOrEmpty(tb.Text) ? " " : tb.Text;
            var singleSz = TextRenderer.MeasureText(txt, _renameFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.SingleLine);
            int innerW = Math.Clamp(singleSz.Width + 10, minBoxW, maxBoxW);
            var wrappedSz = TextRenderer.MeasureText(txt, _renameFont, new Size(Math.Max(20, innerW - 4), int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl);
            int maxInnerH = singleLineH * 4;
            int innerH = Math.Clamp(wrappedSz.Height + 4, singleLineH, maxInnerH);
            int width = innerW + 2;
            int height = innerH + 2;

            int minX = _handles.WorkLeft + 4;
            int maxX = Math.Max(minX, _handles.WorkRight - width - 4);
            int minY = _handles.WorkTop + 4;
            int maxY = Math.Max(minY, _handles.WorkBottom - height - 4);
            int left = Math.Clamp(cellCenterX - width / 2, minX, maxX);
            int top = Math.Clamp(cellTop + textTopRel - 1, minY, maxY);

            uint flags = Win32.SWP_NOACTIVATE | (showWindow ? Win32.SWP_SHOWWINDOW : 0u);
            Win32.SetWindowPos(handle, hwndTopMost, left, top, width, height, flags);
        }

        tb.TextChanged += (_, _) => UpdateRenameBoxBounds(showWindow: false);
        tb.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Commit(true); }
            else if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; Commit(false); }
        };
        tb.LostFocus += (_, _) =>
        {
            // Short grace period prevents menu-close / activation bounce from instantly committing & closing the box.
            if (Environment.TickCount64 - openTick < 250) return;
            Commit(true);
        };

        _renameForm = form;
        UpdateRenameBoxBounds(showWindow: false);
        form.Show();
        UpdateRenameBoxBounds(showWindow: true);
        form.Activate();
        tb.Focus();
        tb.SelectAll();

        // Match Explorer inline rename: highlight only the base name when the visible editing text actually includes
        // the file's real extension (avoids mis-truncating names like "Report.v2" when Windows hides known extensions).
        void SelectEditingRange()
        {
            string full = tb.Text;
            string realExt = !icon.ShellItem.IsFolder && !string.IsNullOrEmpty(icon.ShellItem.FullPath)
                ? Path.GetExtension(icon.ShellItem.FullPath)
                : string.Empty;
            if (!string.IsNullOrEmpty(realExt) &&
                full.Length > realExt.Length &&
                full.EndsWith(realExt, StringComparison.OrdinalIgnoreCase))
            {
                tb.Select(0, full.Length - realExt.Length);
            }
            else
            {
                tb.SelectAll();
            }
        }

        SelectEditingRange();

        // Ensure focus lands on the edit box even after a context-menu close finishes unwinding.
        form.BeginInvoke(new Action(() =>
        {
            if (committed || form.IsDisposed || _renameForm != form) return;
            if (!form.ContainsFocus)
            {
                form.Activate();
                tb.Focus();
            }
            SelectEditingRange();
        }));
    }

    private void RenderAndUploadIconSprite(TrackedIcon icon)
    {
        if (_gpu == null || icon.ShellItem == null) return;
        GetDesktopIconMetrics(out int iconSizePx, out _, out _);
        byte[]? bgra = DesktopShellService.RenderFallbackSpriteBgra(icon.ShellItem, icon.BoundsWidth, icon.BoundsHeight, _handles.Dpi, iconSizePx);
        if (bgra != null)
        {
            _gpu.UploadSpriteBgra(icon.Key, bgra, icon.BoundsWidth, icon.BoundsHeight);
        }
        if (_gpu.TryGetSprite(icon.Key, out var sp))
        {
            lock (_stateLock) icon.CachedSprite = sp;
        }
    }

    private void CloseRenameBox()
    {
        bool hadRenaming;
        lock (_stateLock)
        {
            hadRenaming = _renamingKey != null;
            _renamingKey = null;
        }
        if (_renameForm != null)
        {
            var f = _renameForm;
            _renameForm = null;
            _suppressRenameCommit = true;
            try
            {
                if (!f.IsDisposed) f.Close();
                f.Dispose();
            }
            finally
            {
                _suppressRenameCommit = false;
            }
        }
        _renameFont?.Dispose();
        _renameFont = null;
        if (hadRenaming && _phase == DesktopPhase.CanvasActive)
        {
            RenderCurrentFrameInternal(_engine.CurrentViewportX);
        }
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
                // LastWrite only queues a per-file thumbnail refresh (1.2s debounced), never full Shell re-enumeration!
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
            };
            FileSystemEventHandler onCreated = (_, _) => ScheduleFsSync(180);
            FileSystemEventHandler onDeleted = (_, _) =>
            {
                Interlocked.Exchange(ref _pendingRecycleBinRefresh, 1);
                ScheduleFsSync(180);
            };
            FileSystemEventHandler onModified = (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.FullPath))
                {
                    _dirtySpritePaths[e.FullPath] = 1;
                    ScheduleSpriteRefreshOnly(1200);
                }
            };
            RenamedEventHandler onRename = (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.OldFullPath) && !string.IsNullOrEmpty(e.FullPath))
                {
                    _pendingRenames.Enqueue((e.OldFullPath, e.FullPath));
                }
                ScheduleFsSync(180);
            };
            w.Created += onCreated;
            w.Deleted += onDeleted;
            w.Changed += onModified;
            w.Renamed += onRename;
            w.Error += (_, _) =>
            {
                // Watcher buffer overflow: do a full resync on the next debounce tick (keep _ignoredHiddenShellKeys for multi-monitor).
                ScheduleFsSync(300);
            };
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

        var freshShell = DesktopShellService.TryEnumerateDesktopItems();
        if (freshShell == null) return;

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

            // Remove deleted filesystem icons (preserve #dup-suffixed keys if their canonical key is still present)
            for (int i = _icons.Count - 1; i >= 0; i--)
            {
                var ic = _icons[i];
                string lookupKey = ic.Key;
                int dupIdx = lookupKey.IndexOf("#dup", StringComparison.Ordinal);
                if (dupIdx > 0) lookupKey = lookupKey[..dupIdx];
                if (freshByKey.TryGetValue(lookupKey, out var updated))
                {
                    ic.ShellItem = updated;
                    if (!string.Equals(ic.DisplayName, updated.DisplayName, StringComparison.Ordinal))
                    {
                        ic.DisplayName = updated.DisplayName;
                        newlyAdded.Add(ic);
                        changed = true;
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
                RenderAndUploadIconSprite(ic);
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

    private void RenderCurrentFrameInternal(double viewportX, bool allowDirect = false)
    {
        // UltraSmooth: UI thread / background sync thread never execute GPU draw calls directly
        // except during synchronous canvas activation/recapture (allowDirect: true) to guarantee 0-frame blank.
        if (!allowDirect && !FrameConductor.IsConductorThread && FrameConductor.Active != null)
        {
            FrameConductor.Active.RequestRender();
            return;
        }

        if (_gpu == null || _disposed) return;

        // Serialize reusable scratch buffers across RenderLoop, UI input thread, and STA sync thread (P0-2)
        lock (_renderFrameLock)
        {
            if (_disposed) return;
            _drawItemsBuffer.Clear();
            _dragGhostBuffer.Clear();
            _backdropBoxesBuffer.Clear();

            double renderVp = _gpu.PixelSnapPointSample ? Math.Round(viewportX) : viewportX;
            DesktopGpuRenderer.UiBoxItem? marquee = null;

            lock (_stateLock)
            {
                var mode = _pointerMode;
                Point pressPt = _pressPt;
                Point currentPt = _currentPt;
                double dragStartVp = _dragStartViewportX;
                string? hoveredKey = _hoveredKey;
                string? dropTargetKey = _dropTargetKey;
                string? renamingKey = _renamingKey;
                GetDesktopIconMetrics(out _, out _, out int renameLabelTopRel);

                bool isDragging = mode == PointerMode.DraggingIcons;
                int dragDx = currentPt.X - pressPt.X;
                int dragDy = currentPt.Y - pressPt.Y;

                if (mode == PointerMode.Marquee)
                {
                    float mx = Math.Min(pressPt.X, currentPt.X);
                    float my = Math.Min(pressPt.Y, currentPt.Y);
                    float mw = Math.Abs(currentPt.X - pressPt.X);
                    float mh = Math.Abs(currentPt.Y - pressPt.Y);
                    if (mw > 2 && mh > 2)
                    {
                        marquee = new DesktopGpuRenderer.UiBoxItem(mx, my, mw, mh, MarqueeFill, MarqueeBorder, 1f);
                    }
                }

                for (int i = 0; i < _icons.Count; i++)
                {
                    var ic = _icons[i];
                    var sprite = ic.CachedSprite;
                    if (sprite == null)
                    {
                        if (!_gpu.TryGetSprite(ic.Key, out sprite) || sprite == null) continue;
                        ic.CachedSprite = sprite;
                    }

                    bool isSelected = _selectedKeys.Contains(ic.Key);
                    bool isHovered = string.Equals(ic.Key, hoveredKey, StringComparison.OrdinalIgnoreCase);
                    bool isDropTarget = string.Equals(ic.Key, dropTargetKey, StringComparison.OrdinalIgnoreCase);

                    // Use cell center consistently with HitTestIconAtScreenPoint / UpdateMarqueeSelection so WrapAround seams align 1:1.
                    double cellScreenLeft = Math.Round(_engine.VirtualToScreenX(ic.VirtualX + ic.ItemBoundsOffsetX + ic.BoundsWidth * 0.5, renderVp) - ic.BoundsWidth * 0.5);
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

                        double virtLeft = cellScreenLeft + sprite.OffsetFromItemLeft;
                        int screenY = ic.VirtualY + ic.ItemBoundsOffsetY + sprite.OffsetFromItemTop;
                        float alpha = (isDragging && isSelected) ? 0.35f : 1.0f;

                        // While inline-renaming this icon, crop out its old label region so only the icon graphic shows above the edit box.
                        DesktopGpuRenderer.CachedSprite drawSprite = sprite;
                        if (renamingKey != null && string.Equals(ic.Key, renamingKey, StringComparison.OrdinalIgnoreCase))
                        {
                            int cropH = Math.Clamp(renameLabelTopRel - sprite.OffsetFromItemTop - 1, 16, sprite.Height);
                            if (cropH < sprite.Height)
                            {
                                float frac = cropH / (float)sprite.Height;
                                drawSprite = new DesktopGpuRenderer.CachedSprite
                                {
                                    Key = sprite.Key,
                                    AtlasPage = sprite.AtlasPage,
                                    AtlasX = sprite.AtlasX,
                                    AtlasY = sprite.AtlasY,
                                    Width = sprite.Width,
                                    Height = cropH,
                                    OffsetFromItemLeft = sprite.OffsetFromItemLeft,
                                    OffsetFromItemTop = sprite.OffsetFromItemTop,
                                    ItemBoundsWidth = sprite.ItemBoundsWidth,
                                    ItemBoundsHeight = sprite.ItemBoundsHeight,
                                    WasFullyInsideOnCapture = sprite.WasFullyInsideOnCapture,
                                    U0 = sprite.U0,
                                    V0 = sprite.V0,
                                    U1 = sprite.U1,
                                    V1 = sprite.V0 + (sprite.V1 - sprite.V0) * frac
                                };
                            }
                        }

                        // Pre-mapped integer screen-space sprite position -> identical pixel grid & step timing as windows.
                        _drawItemsBuffer.Add(new DesktopGpuRenderer.SpriteDrawItem(drawSprite, virtLeft, screenY, alpha, IsScreenSpace: true));
                    }

                    // Floating 320Hz drag ghost follows cursor seamlessly even across edge-scrolled screens!
                    if (isDragging && isSelected)
                    {
                        double origScreenLeft = _engine.VirtualToScreenX(
                            ic.VirtualX + ic.ItemBoundsOffsetX + sprite.OffsetFromItemLeft + sprite.Width * 0.5,
                            dragStartVp) - sprite.Width * 0.5;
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
        int workBottomLocal = (_handles.WorkTop - _handles.MonitorTop) + _handles.WorkHeight;
        int maxRows = Math.Max(1, (workBottomLocal - _gridOriginY) / _iconSpacingY);
        int row = (int)Math.Round((virtualY - _gridOriginY) / (double)_iconSpacingY);
        return Math.Clamp(row, 0, maxRows - 1);
    }

    private (int col, int row) FindNearestFreeCell(int targetCol, int targetRow, HashSet<(int col, int row)> occupied)
    {
        int workBottomLocal = (_handles.WorkTop - _handles.MonitorTop) + _handles.WorkHeight;
        int maxRows = Math.Max(1, (workBottomLocal - _gridOriginY) / _iconSpacingY);
        int totalCols = Math.Max(1, _engine.TotalWidth / _iconSpacingX);

        int NormCol(int c) => _settings.BoundaryMode == BoundaryMode.WrapAround
            ? ((c % totalCols) + totalCols) % totalCols
            : Math.Clamp(c, 0, totalCols - 1);

        int nc = NormCol(targetCol);
        int nr = Math.Clamp(targetRow, 0, maxRows - 1);
        if (!occupied.Contains((nc, nr))) return (nc, nr);

        int maxRadius = totalCols + maxRows;
        for (int radius = 1; radius <= maxRadius; radius++)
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
        int selectedCount;
        lock (_stateLock) selectedCount = _selectedKeys.Count;
        sb.AppendLine($"Engine: RouteA_NativeSpriteCanvas | Phase={_phase} | Sprites={_gpu?.CachedSpriteCount ?? 0} | Selected={selectedCount}");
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
        int BoundsBottom,
        DesktopShellItem? ShellItem);

    /// <summary>
    /// Pure zero-injection IFolderView COM reader. Returns null ONLY when COM is unavailable (caller keeps native desktop visible),
    /// and returns an empty list for a genuinely empty desktop (never falls back to OpenProcess/VirtualAllocEx).
    /// Each item carries its exact PIDL-bound DesktopShellItem so positions, menus and open/delete verbs cannot mismatch.
    /// </summary>
    private List<RawDesktopIcon>? ReadDesktopIconsViaCom(bool includeBounds)
    {
        int offsetToLocalX = _handles.DefViewLeft - _handles.MonitorLeft;
        int offsetToLocalY = _handles.DefViewTop - _handles.MonitorTop;

        var comIcons = DesktopShellService.ReadDesktopIconsViaFolderView();
        if (comIcons == null) return null;

        var result = new List<RawDesktopIcon>(comIcons.Count);
        int estW = Math.Max(64, _iconSpacingX);
        int estH = Math.Max(80, _iconSpacingY - 18);

        for (int i = 0; i < comIcons.Count; i++)
        {
            var item = comIcons[i];
            int lx = item.X + offsetToLocalX;
            int ly = item.Y + offsetToLocalY;

            if (_handles.DefViewWidth > _handles.ScreenWidth + 8 &&
                (lx + estW < -40 || lx > _handles.ScreenWidth + 40))
            {
                continue;
            }
            if (_handles.DefViewHeight > _handles.ScreenHeight + 8 &&
                (ly + estH < -40 || ly > _handles.ScreenHeight + 40))
            {
                continue;
            }

            string name = string.IsNullOrEmpty(item.ShellItem.DisplayName) ? $"__icon_{i}" : item.ShellItem.DisplayName;
            string key = item.ShellItem.Key;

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
                ly + estH,
                item.ShellItem));
        }
        return result;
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
        int minX = Math.Max(0, _handles.WorkLeft - _handles.MonitorLeft);
        int maxX = Math.Max(minX, minX + _handles.WorkWidth - Math.Max(48, _iconSpacingX / 2));
        return Math.Clamp(x, minX, maxX);
    }

    private int ClampToVisibleY(int y)
    {
        int minY = Math.Max(0, _handles.WorkTop - _handles.MonitorTop);
        int maxY = Math.Max(minY, minY + _handles.WorkHeight - Math.Max(48, _iconSpacingY / 2));
        return Math.Clamp(y, minY, maxY);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeSignaled, 1) != 0) return;
        _disposed = true;
        if (_gpu != null)
        {
            _gpu.CanvasMouseDown -= OnCanvasMouseDown;
            _gpu.CanvasMouseMove -= OnCanvasMouseMove;
            _gpu.CanvasMouseUp -= OnCanvasMouseUp;
            _gpu.CanvasMouseDoubleClick -= OnCanvasDoubleClick;
            _gpu.CanvasMouseWheel -= OnCanvasMouseWheel;
            _gpu.CanvasKeyDown -= OnCanvasKeyDown;
            _gpu.CanvasCharInput -= OnCanvasCharInput;
            _gpu.CanvasCaptureLost -= OnCanvasCaptureLost;
            _gpu.CanvasFilesDropped -= OnCanvasFilesDropped;
            _gpu.DeviceRecovered -= OnGpuDeviceRecovered;
        }
        StopDesktopWatchers();
        _fsSyncDebounceTimer.Dispose();
        try { _fsSyncWake.Set(); } catch { }
        bool syncExited = false;
        try { syncExited = _fsSyncThread.Join(1500); } catch { }
        if (syncExited) { try { _fsSyncWake.Dispose(); } catch { } }

        // Ensure native desktop is always left visible on dispose.
        lock (_nativeOpLock)
        {
            try
            {
                _gpu?.HideOverlay();
                if (Win32.IsWindow(_handles.DefView))
                {
                    Win32.ShowWindow(_handles.ListView, Win32.SW_SHOWNA);
                    Win32.ShowWindow(_handles.DefView, Win32.SW_SHOWNA);
                }
            }
            catch { }
        }
        _edgeScrollTimer.Stop();
        _edgeScrollTimer.Dispose();
        try { CloseRenameBox(); } catch { }
        try { _quickSearch?.Close(); _quickSearch?.Dispose(); _quickSearch = null; } catch { }
    }

    private int _disposeSignaled;

    #endregion
}
