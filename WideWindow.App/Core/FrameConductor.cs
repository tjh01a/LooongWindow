using System.Diagnostics;
using System.Runtime.InteropServices;
using WideWindow.Desktop;
using WideWindow.Diagnostics;
using WideWindow.Interop;
using WideWindow.Windows;

namespace WideWindow.Core;

/// <summary>
/// UltraSmooth VBlank-locked frame conductor:
/// - Single dedicated thread owns the DwmFlush wait, analytical spring advance, window move push and D3D11 icon render.
/// - UI thread NEVER executes GPU draws directly; all hover/marquee/drag/recapture redraws post a dirty flag and wake this thread.
/// - Physics uses exact closed-form damped spring integration, so frame interval variations never distort the motion curve.
/// - Subpixel linear sampling during motion (zero integer-quantization step judder); integer pixel snap on settle for razor-sharp text.
/// - In Mode B, icons render at full display refresh on every VBlank while window batches run at their own backlog-free cadence.
/// - When idle and not animating, thread blocks on an event handle (0% CPU, zero DwmFlush polling).
/// </summary>
public sealed class FrameConductor : IDisposable
{
    public static FrameConductor? Active { get; private set; }
    private static int _conductorThreadId;
    public static bool IsConductorThread =>
        Volatile.Read(ref _conductorThreadId) != 0 && Thread.CurrentThread.ManagedThreadId == Volatile.Read(ref _conductorThreadId);

    private readonly VirtualSpaceEngine _engine;
    private readonly DesktopIconDriver _driver;
    private readonly WindowManagerDriver _windowDriver;
    private readonly AppSettings _settings;

    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private int _uiDirty;
    private volatile bool _disposed;
    private long _lastTickTs;
    private long _framesDrawn;
    private long _modeBDispatchCount;

    public long FramesDrawn => Interlocked.Read(ref _framesDrawn);
    public long ModeBDispatchCount => Interlocked.Read(ref _modeBDispatchCount);

    public FrameConductor(VirtualSpaceEngine engine, DesktopIconDriver driver, WindowManagerDriver windowDriver, AppSettings settings)
    {
        _engine = engine;
        _driver = driver;
        _windowDriver = windowDriver;
        _settings = settings;
        _thread = new Thread(Loop)
        {
            Name = "LooongWindow.FrameConductor",
            IsBackground = true,
            Priority = ThreadPriority.Highest
        };
    }

    public void Start()
    {
        _engine.ExternalDriveMode = true;
        _engine.StateChanged += OnEngineStateChanged;
        Active = this;
        _thread.Start();
    }

    private void OnEngineStateChanged()
    {
        if (_disposed) return;
        try { _wake.Set(); } catch (ObjectDisposedException) { }
    }

    public void RequestRender()
    {
        if (_disposed) return;
        Interlocked.Exchange(ref _uiDirty, 1);
        try { _wake.Set(); } catch (ObjectDisposedException) { }
    }

    private void Loop()
    {
        Volatile.Write(ref _conductorThreadId, Environment.CurrentManagedThreadId);
        Win32.DisableCurrentThreadEcoQoS();
        try
        {
            while (!_disposed)
            {
                bool animating = _engine.IsAnimating;
                if (!animating && Volatile.Read(ref _uiDirty) == 0)
                {
                    _wake.WaitOne(Timeout.Infinite);
                    if (_disposed) break;
                    _lastTickTs = 0;
                    continue;
                }

                // Align to next display VBlank (measured ~3.125ms p50 on 320Hz panel).
                // Guard against DWM unavailable (session lock / RDP / display switch) so we never spin at 100% CPU.
                long flushT0 = Stopwatch.GetTimestamp();
                int flushHr = DwmFlush();
                DebugLogger.Telemetry.LastDwmFlushMs = Stopwatch.GetElapsedTime(flushT0).TotalMilliseconds;
                if (flushHr != 0)
                {
                    Thread.Sleep(4);
                }

                long nowTs = Stopwatch.GetTimestamp();
                bool firstFrameAfterIdle = _lastTickTs == 0;
                double dt = firstFrameAfterIdle
                    ? (1.0 / Math.Max(60, _engine.RefreshRateHz))
                    : (nowTs - _lastTickTs) / (double)Stopwatch.Frequency;
                _lastTickTs = nowTs;

                double vp = _engine.AdvanceExternal(dt, out bool settledNow);
                bool stillAnimating = _engine.IsAnimating;
                bool uiDirtyNow = Interlocked.Exchange(ref _uiDirty, 0) != 0;

                if (animating && !firstFrameAfterIdle)
                {
                    _engine.RecordExternalInterval(dt * 1000.0);
                }

                if (settledNow)
                {
                    // Final frame: push exact settled viewport to windows (with snapshot save) and draw crisp snapped icons.
                    if (_windowDriver.IsModeBActive) _windowDriver.OnAnimationSettled(vp);
                    RenderOnConductor(vp, crisp: true);
                    _engine.RaiseFrameTickExternal(vp);
                    _engine.RaiseAnimationSettledExternal(vp);
                }
                else if (animating && _windowDriver.IsModeBActive)
                {
                    // Icons render on EVERY VBlank frame (full display refresh, up to 320Hz).
                    // Windows are pushed to the dedicated mover thread on EVERY VBlank too (latest-wins coalescing).
                    bool dispatched = _windowDriver.ApplyViewportLockstep(vp, 0.0, forceAll: false);
                    if (dispatched)
                    {
                        Interlocked.Increment(ref _modeBDispatchCount);
                    }
                    RenderOnConductor(vp, crisp: true);
                    _engine.RaiseFrameTickExternal(vp);
                }
                else
                {
                    // Mode A motion OR idle UI-dirty redraw (hover/marquee/drag/recapture).
                    RenderOnConductor(vp, crisp: true);
                    if (animating || stillAnimating)
                    {
                        _engine.RaiseFrameTickExternal(vp);
                    }
                }

#if DEBUG
                if (SpringTrace.Enabled)
                {
                    int vpInt = (int)Math.Round(vp);
                    _windowDriver.TryGetTraceSample(vpInt, out int exp, out int applied, out int act);
                    SpringTrace.Frame(dt * 1000.0, vp, vpInt, _engine.LastVelocityX, exp, applied, act, stillAnimating);
                }
#endif
            }
        }
        catch (Exception ex)
        {
            DebugLogger.Log("Conductor", $"Conductor loop exited with exception: {ex}");
        }
        finally
        {
            Volatile.Write(ref _conductorThreadId, 0);
        }
    }

    private void RenderOnConductor(double vp, bool crisp)
    {
        var gpu = _driver.GpuRenderer;
        if (gpu != null) gpu.PixelSnapPointSample = crisp;
        _driver.ApplyViewport(vp);
        Interlocked.Increment(ref _framesDrawn);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _engine.StateChanged -= OnEngineStateChanged;
        try { _wake.Set(); } catch { }
        bool exited = true;
        if (_thread.IsAlive) exited = _thread.Join(2000);
        if (ReferenceEquals(Active, this)) Active = null;
        if (exited)
        {
            try { _wake.Dispose(); } catch { }
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();
}
