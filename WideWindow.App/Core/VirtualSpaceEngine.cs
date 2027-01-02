using System.Diagnostics;
using WideWindow.Diagnostics;
using WideWindow.Interop;

namespace WideWindow.Core;

/// <summary>
/// Virtual wide-canvas coordinate math and DwmFlush-paced smooth interpolation engine.
/// - Consumes 0% CPU when idle by blocking on an event until scroll input arrives.
/// - Generation counter prevents FrameTick / AnimationSettled races.
/// - Ring buffer computes true p50/p95/p99/max frame-interval metrics for Debug Inspector.
/// </summary>
public sealed class VirtualSpaceEngine : IDisposable
{
    private const int IntervalRingSize = 4096;

    private readonly object _stateLock = new();
    private readonly AutoResetEvent _wakeEvent = new(false);
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread? _renderThread;

    private readonly double[] _intervalRing = new double[IntervalRingSize];
#if DEBUG
    private int _intervalWriteIdx;
#endif
    private int _intervalCount;
    private long _dropCount;
    private double _targetVsyncMs = 1000.0 / 60.0;
    private int _detectedRefreshHz = 60;

    private volatile int _screenWidth;
    private volatile int _screenMultiplier;
    private volatile BoundaryMode _boundaryMode;
    private double _stepPixelsPerNotch;
    private double _stiffness;    // Natural angular frequency ω (rad/s)
    private double _dampingRatio; // ζ: <1.0 = silky Q-elastic overshoot, 1.0 = critically damped
    private bool _invertScroll;

    private double _unwrappedCurrentX;
    private double _unwrappedTargetX;
    private double _velocityX;
    private long _impulseGeneration;
    private volatile bool _isAnimating;
    private volatile bool _disposed;

    // Optional timed Ease-Out Cubic glide (used for crisp 220-320ms Taskbar / Alt+Tab cross-screen focus)
    private bool _isGliding;
    private double _glideStartX;
    private double _glideTargetX;
    private double _glideElapsedSec;
    private double _glideDurationSec;

    public event Action<double>? FrameTick;
    public event Action<double>? AnimationSettled;

    // UltraSmooth external VBlank conductor support:
    // When ExternalDriveMode is true, the engine's internal thread sleeps on _wakeEvent and a dedicated
    // VBlank-locked conductor drives AdvanceExternal(dt) so physics, window moves and GPU rendering share one clock.
    public volatile bool ExternalDriveMode;
    public event Action? StateChanged;

    public void RecordExternalInterval(double ms) => RecordInterval(ms);

    public void RaiseAnimationSettledExternal(double viewportX)
    {
        try { AnimationSettled?.Invoke(viewportX); } catch { }
    }

    public void RaiseFrameTickExternal(double viewportX)
    {
        try { FrameTick?.Invoke(viewportX); } catch { }
    }

    public int ScreenWidth
    {
        get { lock (_stateLock) return _screenWidth; }
    }

    public int TotalWidth
    {
        get { lock (_stateLock) return _screenWidth * _screenMultiplier; }
    }

    public int ScreenMultiplier
    {
        get { lock (_stateLock) return _screenMultiplier; }
    }

    public BoundaryMode BoundaryMode
    {
        get { lock (_stateLock) return _boundaryMode; }
    }

    public int RefreshRateHz
    {
        get { lock (_stateLock) return _detectedRefreshHz; }
    }

    public double CurrentViewportX
    {
        get
        {
            lock (_stateLock)
            {
                return (int)Math.Round(NormalizeViewport(_unwrappedCurrentX, _screenWidth, _screenMultiplier, _boundaryMode));
            }
        }
    }

    public double TargetViewportX
    {
        get
        {
            lock (_stateLock)
            {
                return NormalizeViewport(_unwrappedTargetX, _screenWidth, _screenMultiplier, _boundaryMode);
            }
        }
    }

    public bool IsAnimating => _isAnimating;

    public double LastVelocityX
    {
        get { lock (_stateLock) return _velocityX; }
    }

    public VirtualSpaceEngine(int screenWidth, int refreshRateHz, AppSettings settings, bool externalDriveMode = false)
    {
        _screenWidth = Math.Max(320, screenWidth);
        _detectedRefreshHz = Math.Clamp(refreshRateHz, 30, 1000);
        _targetVsyncMs = 1000.0 / _detectedRefreshHz;
        DebugLogger.Telemetry.TargetVsyncMs = _targetVsyncMs;
        ExternalDriveMode = externalDriveMode;
        ApplySettings(settings);

        if (!externalDriveMode)
        {
            _renderThread = new Thread(RenderLoop)
            {
                Name = "LooongWindow.AnimationLoop",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            _renderThread.Start();
        }
    }

    public void ApplySettings(AppSettings settings)
    {
        bool clamped = false;
        lock (_stateLock)
        {
            _screenMultiplier = Math.Clamp(settings.ScreenMultiplier, 2, 10);
            _boundaryMode = settings.BoundaryMode;
            _stepPixelsPerNotch = settings.StepPixelsPerNotch;
            _stiffness = Math.Clamp(settings.SmoothnessStiffness, 6.0, 36.0);
            _dampingRatio = Math.Clamp(settings.DampingRatio, 0.45, 1.25);
            _invertScroll = settings.InvertScroll;

            if (_boundaryMode == BoundaryMode.Bounded)
            {
                double half = GetBoundedHalfSpan(_screenWidth, _screenMultiplier);
                double prev = _unwrappedCurrentX;
                _unwrappedTargetX = Math.Clamp(_unwrappedTargetX, -half, half);
                _unwrappedCurrentX = Math.Clamp(_unwrappedCurrentX, -half, half);
                clamped = Math.Abs(_unwrappedCurrentX - prev) > 0.01;
            }
        }
        StateChanged?.Invoke();
        if (clamped) FrameConductor.Active?.RequestRender();
    }

    public void UpdateScreenWidth(int screenWidth, int refreshRateHz = 0)
    {
        lock (_stateLock)
        {
            _screenWidth = Math.Max(320, screenWidth);
            if (refreshRateHz >= 30)
            {
                _detectedRefreshHz = Math.Clamp(refreshRateHz, 30, 1000);
                _targetVsyncMs = 1000.0 / _detectedRefreshHz;
                DebugLogger.Telemetry.TargetVsyncMs = _targetVsyncMs;
            }
        }
        StateChanged?.Invoke();
    }

    public void AddWheelImpulse(int wheelDelta)
    {
        if (wheelDelta == 0 || _disposed) return;

        lock (_stateLock)
        {
            double notches = -wheelDelta / 120.0;
            if (_invertScroll) notches = -notches;

            double deltaPx = notches * _stepPixelsPerNotch;
            _unwrappedTargetX += deltaPx;

            // Pure physical 2nd-order spring-damper response:
            // Do NOT inject an unphysical velocity kick when critically damped / overdamped (ζ >= 1.0),
            // otherwise high-ζ settings falsely overshoot and lose their smooth damped feel!
            // Only add a gentle, controlled momentum nudge in the underdamped playful range (ζ < 0.90).
            if (_dampingRatio < 0.90)
            {
                double underRatio = Math.Clamp((0.90 - _dampingRatio) / 0.45, 0.0, 1.0);
                // If user reverses scroll direction, clear opposing momentum kick cleanly for crisp control
                if (Math.Sign(deltaPx) == Math.Sign(_velocityX) || Math.Abs(_velocityX) < 50.0)
                {
                    _velocityX += deltaPx * (0.65 * underRatio);
                }
                _velocityX = Math.Clamp(_velocityX, -12000.0, 12000.0);
            }

            if (_boundaryMode == BoundaryMode.Bounded)
            {
                double half = GetBoundedHalfSpan(_screenWidth, _screenMultiplier);
                _unwrappedTargetX = Math.Clamp(_unwrappedTargetX, -half, half);
            }

            _isGliding = false;
            _inLanding = false;
            _crossCount = 0;
            _prevXRel = 0;
            _impulseGeneration++;
            _isAnimating = true;
            DebugLogger.Telemetry.TargetX = NormalizeViewport(_unwrappedTargetX, _screenWidth, _screenMultiplier, _boundaryMode);
            DebugLogger.Telemetry.IsAnimating = true;
        }

        if (!ExternalDriveMode) _wakeEvent.Set();
        StateChanged?.Invoke();
    }

    public void ScrollTo(double normalizedTargetX, double? easeOutDurationMs = null)
    {
        if (_disposed) return;

        lock (_stateLock)
        {
            double total = _screenWidth * (double)_screenMultiplier;
            if (_boundaryMode == BoundaryMode.WrapAround)
            {
                double currentNorm = WrapSigned(_unwrappedCurrentX, total);
                double shortestDelta = WrapSigned(normalizedTargetX - currentNorm, total);
                _unwrappedTargetX = _unwrappedCurrentX + shortestDelta;
            }
            else
            {
                double half = GetBoundedHalfSpan(_screenWidth, _screenMultiplier);
                _unwrappedTargetX = Math.Clamp(normalizedTargetX, -half, half);
            }

            _inLanding = false;
            _crossCount = 0;
            _prevXRel = 0;
            if (easeOutDurationMs.HasValue && easeOutDurationMs.Value > 10)
            {
                _isGliding = true;
                _glideStartX = _unwrappedCurrentX;
                _glideTargetX = _unwrappedTargetX;
                _glideElapsedSec = 0;
                _glideDurationSec = Math.Clamp(easeOutDurationMs.Value, 80, 1200) / 1000.0;
                _velocityX = 0;
            }
            else
            {
                _isGliding = false;
            }

            _impulseGeneration++;
            _isAnimating = true;
            DebugLogger.Telemetry.TargetX = NormalizeViewport(_unwrappedTargetX, _screenWidth, _screenMultiplier, _boundaryMode);
            DebugLogger.Telemetry.IsAnimating = true;
        }

        if (!ExternalDriveMode) _wakeEvent.Set();
        StateChanged?.Invoke();
    }

    public void SnapTo(double viewportX)
    {
        lock (_stateLock)
        {
            double target = NormalizeViewport(viewportX, _screenWidth, _screenMultiplier, _boundaryMode);
            _unwrappedCurrentX = target;
            _unwrappedTargetX = target;
            _velocityX = 0;
            _isGliding = false;
            _inLanding = false;
            _crossCount = 0;
            _prevXRel = 0;
            _impulseGeneration++;
            _isAnimating = false;
            DebugLogger.Telemetry.TargetX = target;
            DebugLogger.Telemetry.ViewportX = target;
            DebugLogger.Telemetry.IsAnimating = false;
        }
        if (!ExternalDriveMode) _wakeEvent.Set();
        StateChanged?.Invoke();
    }

    public void SnapToOrigin()
    {
        lock (_stateLock)
        {
            _unwrappedCurrentX = 0;
            _unwrappedTargetX = 0;
            _velocityX = 0;
            _isGliding = false;
            _inLanding = false;
            _crossCount = 0;
            _prevXRel = 0;
            _impulseGeneration++;
            _isAnimating = false;
            DebugLogger.Telemetry.TargetX = 0;
            DebugLogger.Telemetry.ViewportX = 0;
            DebugLogger.Telemetry.IsAnimating = false;
        }
        if (!ExternalDriveMode) _wakeEvent.Set();
        StateChanged?.Invoke();
    }

    public void StopImmediately()
    {
        lock (_stateLock)
        {
            _unwrappedTargetX = _unwrappedCurrentX;
            _velocityX = 0;
            _isGliding = false;
            _inLanding = false;
            _crossCount = 0;
            _prevXRel = 0;
            if (_boundaryMode == BoundaryMode.WrapAround)
            {
                double total = _screenWidth * (double)_screenMultiplier;
                _unwrappedCurrentX = WrapSigned(_unwrappedCurrentX, total);
                _unwrappedTargetX = _unwrappedCurrentX;
            }
            _impulseGeneration++;
            _isAnimating = false;
            DebugLogger.Telemetry.TargetX = NormalizeViewport(_unwrappedTargetX, _screenWidth, _screenMultiplier, _boundaryMode);
            DebugLogger.Telemetry.IsAnimating = false;
        }
        if (!ExternalDriveMode) _wakeEvent.Set();
        StateChanged?.Invoke();
    }

    // C¹-continuous tail landing: once within ~2.2px and moving slowly, decelerate quadratically preserving the
    // exact entry velocity (zero velocity discontinuity, zero pause-then-jump hiccup, and zero 170ms 1px crawl).
    private const double LandingBandPx = 2.2;
    private const double LandingBandVelPxPerSec = 30.0;
    private bool _inLanding;
    private int _crossCount;
    private double _prevXRel;
    private double _landingStartX;
    private double _landingDurationSec;
    private double _landingElapsedSec;

    /// <summary>Exact closed-form analytical damped-spring integration over measured dt (immune to frame-time ripple).
    /// Returns the INTEGER-snapped viewport shared by icons and windows so both step in exact lockstep.</summary>
    public double AdvanceExternal(double dtSeconds, out bool settledNow)
    {
        settledNow = false;
        double vp;
        lock (_stateLock)
        {
            if (!_isAnimating || _disposed)
            {
                vp = NormalizeViewport(_unwrappedCurrentX, _screenWidth, _screenMultiplier, _boundaryMode);
                DebugLogger.Telemetry.ViewportX = vp;
                return (int)Math.Round(vp);
            }

            double dt = Math.Clamp(dtSeconds, 0.0002, 0.06);
            if (_isGliding)
            {
                _glideElapsedSec += dt;
                double p = Math.Clamp(_glideElapsedSec / _glideDurationSec, 0.0, 1.0);
                double eased = 1.0 - Math.Pow(1.0 - p, 3.0);
                _unwrappedCurrentX = _glideStartX + (_glideTargetX - _glideStartX) * eased;
                if (p >= 1.0)
                {
                    _isGliding = false;
                    FinishLandingNow();
                    settledNow = true;
                }
            }
            else
            {
                if (!_inLanding)
                {
                    double xRel = _unwrappedCurrentX - _unwrappedTargetX;
                    double vRel = _velocityX;
                    StepAnalyticSpring(ref xRel, ref vRel, _stiffness, _dampingRatio, dt);
                    _unwrappedCurrentX = _unwrappedTargetX + xRel;
                    _velocityX = vRel;
                    if (_prevXRel != 0 && Math.Sign(xRel) != Math.Sign(_prevXRel)) _crossCount++;
                    _prevXRel = xRel;

                    if (_boundaryMode == BoundaryMode.Bounded)
                    {
                        double half = GetBoundedHalfSpan(_screenWidth, _screenMultiplier);
                        if (_unwrappedCurrentX < -half - 120) { _unwrappedCurrentX = -half - 120; _velocityX *= 0.25; }
                        else if (_unwrappedCurrentX > half + 120) { _unwrappedCurrentX = half + 120; _velocityX *= 0.25; }
                    }

                    double absRemain = Math.Abs(_unwrappedTargetX - _unwrappedCurrentX);
                    double absVel = Math.Abs(_velocityX);
                    bool alreadyOnTargetPixel = absRemain < 0.48 && absVel < 35.0;
                    bool endBounce = (_crossCount >= 1 && absRemain < 2.2 && absVel < 40.0) || (_crossCount >= 2 && absRemain < 4.0);
                    if (absRemain < 0.08 || alreadyOnTargetPixel)
                    {
                        FinishLandingNow();
                        settledNow = true;
                    }
                    else if (endBounce || (absRemain < LandingBandPx && absVel < LandingBandVelPxPerSec))
                    {
                        // Constant-deceleration quadratic tail: T = 2*d/v0 guarantees x'(0) == v0 (exact C¹ continuity, no brake-then-jolt).
                        _inLanding = true;
                        _landingStartX = _unwrappedCurrentX;
                        _landingElapsedSec = 0;
                        _landingDurationSec = Math.Clamp((2.0 * absRemain) / Math.Max(absVel, 18.0), 0.025, 0.11);
                    }
                }
                else
                {
                    _landingElapsedSec += dt;
                    double p = _landingDurationSec > 0 ? Math.Clamp(_landingElapsedSec / _landingDurationSec, 0.0, 1.0) : 1.0;
                    double inv = 1.0 - p;
                    double e = 1.0 - inv * inv; // Quadratic ease-out: monotone deceleration from entry velocity to 0
                    _unwrappedCurrentX = _landingStartX + (_unwrappedTargetX - _landingStartX) * e;
                    if (p >= 1.0 || Math.Abs(_unwrappedTargetX - _unwrappedCurrentX) < 0.48)
                    {
                        _inLanding = false;
                        FinishLandingNow();
                        settledNow = true;
                    }
                }
            }

            vp = NormalizeViewport(_unwrappedCurrentX, _screenWidth, _screenMultiplier, _boundaryMode);
            DebugLogger.Telemetry.ViewportX = vp;
            return (int)Math.Round(vp);
        }
    }

    private void FinishLandingNow()
    {
        _unwrappedCurrentX = _unwrappedTargetX;
        _velocityX = 0;
        if (_boundaryMode == BoundaryMode.WrapAround)
        {
            double total = _screenWidth * (double)_screenMultiplier;
            _unwrappedCurrentX = WrapSigned(_unwrappedCurrentX, total);
            _unwrappedTargetX = _unwrappedCurrentX;
        }
        _isAnimating = false;
        DebugLogger.Telemetry.IsAnimating = false;
    }

    private static void StepAnalyticSpring(ref double x, ref double v, double omega, double zeta, double dt)
    {
        if (omega <= 0) return;
        omega = Math.Clamp(omega, 1.0, 80.0);
        zeta = Math.Max(0.05, zeta);

        if (zeta < 0.999)
        {
            double wd = omega * Math.Sqrt(1.0 - zeta * zeta);
            double e = Math.Exp(-zeta * omega * dt);
            double cos = Math.Cos(wd * dt);
            double sin = Math.Sin(wd * dt);
            double xNew = e * (x * cos + ((v + zeta * omega * x) / wd) * sin);
            double vNew = e * (v * cos - ((zeta * omega * v + omega * omega * x) / wd) * sin);
            x = xNew; v = vNew;
        }
        else if (zeta <= 1.001)
        {
            double e = Math.Exp(-omega * dt);
            double c = v + omega * x;
            double xNew = e * (x + c * dt);
            double vNew = e * (v - omega * c * dt);
            x = xNew; v = vNew;
        }
        else
        {
            double s = Math.Sqrt(zeta * zeta - 1.0);
            double r1 = -omega * (zeta - s);
            double r2 = -omega * (zeta + s);
            double e1 = Math.Exp(r1 * dt);
            double e2 = Math.Exp(r2 * dt);
            double c2 = (v - r1 * x) / (r2 - r1);
            double c1 = x - c2;
            x = c1 * e1 + c2 * e2;
            v = c1 * r1 * e1 + c2 * r2 * e2;
        }
    }

    /// <summary>Lock-free VirtualToScreenX for per-window hot loops (avoids hundreds of lock acquisitions per batch).</summary>
    public double VirtualToScreenXFast(double virtualX, double viewportX)
    {
        int sw = _screenWidth;
        int mult = _screenMultiplier;
        BoundaryMode mode = _boundaryMode;
        if (mode == BoundaryMode.WrapAround)
        {
            double total = sw * (double)mult;
            double deltaFromCenter = WrapSigned(virtualX - (viewportX + sw * 0.5), total);
            return deltaFromCenter + sw * 0.5;
        }
        return virtualX - viewportX;
    }

    public double VirtualToScreenX(double virtualX, double viewportX)
    {
        int sw, mult;
        BoundaryMode mode;
        lock (_stateLock)
        {
            sw = _screenWidth;
            mult = _screenMultiplier;
            mode = _boundaryMode;
        }

        if (mode == BoundaryMode.WrapAround)
        {
            double total = sw * (double)mult;
            double screenCenterInVirtual = viewportX + sw * 0.5;
            double deltaFromCenter = WrapSigned(virtualX - screenCenterInVirtual, total);
            return deltaFromCenter + sw * 0.5;
        }

        return virtualX - viewportX;
    }

    public double ScreenToVirtualX(double screenX)
    {
        lock (_stateLock)
        {
            double viewport = NormalizeViewport(_unwrappedCurrentX, _screenWidth, _screenMultiplier, _boundaryMode);
            double raw = viewport + screenX;
            if (_boundaryMode == BoundaryMode.WrapAround)
            {
                double total = _screenWidth * (double)_screenMultiplier;
                return WrapPositive(raw, total);
            }
            return raw;
        }
    }

    public void SnapshotPercentiles()
    {
        int count;
        double[] copy;
        long drops;
        lock (_stateLock)
        {
            count = _intervalCount;
            if (count <= 0) return;
            copy = new double[count];
            Array.Copy(_intervalRing, copy, count);
            drops = _dropCount;
        }

        Array.Sort(copy);
        var t = DebugLogger.Telemetry;
        t.IntervalP50Ms = copy[(int)(count * 0.50)];
        t.IntervalP95Ms = copy[Math.Min(count - 1, (int)(count * 0.95))];
        t.IntervalP99Ms = copy[Math.Min(count - 1, (int)(count * 0.99))];
        t.IntervalMaxMs = copy[count - 1];
        t.IntervalDrops = drops;
    }

    public static double WrapSigned(double value, double period)
    {
        if (period <= 0) return value;
        double r = value % period;
        double half = period * 0.5;
        if (r >= half) r -= period;
        else if (r < -half) r += period;
        return r;
    }

    public static double WrapPositive(double value, double period)
    {
        if (period <= 0) return value;
        double r = value % period;
        if (r < 0) r += period;
        return r;
    }

    private static double GetBoundedHalfSpan(int screenWidth, int multiplier) =>
        (multiplier - 1) * screenWidth * 0.5;

    private static double NormalizeViewport(double x, int screenWidth, int multiplier, BoundaryMode mode)
    {
        if (mode == BoundaryMode.WrapAround)
        {
            return WrapSigned(x, screenWidth * (double)multiplier);
        }
        double half = GetBoundedHalfSpan(screenWidth, multiplier);
        return Math.Clamp(x, -half, half);
    }

    public void ResetPerfStats()
    {
        lock (_stateLock)
        {
            Array.Clear(_intervalRing);
#if DEBUG
            _intervalWriteIdx = 0;
#endif
            _intervalCount = 0;
            _dropCount = 0;
        }
        DebugLogger.Telemetry.ResetPerfCounters();
    }

    private void RecordInterval(double ms)
    {
#if DEBUG
        lock (_stateLock)
        {
            _intervalRing[_intervalWriteIdx] = ms;
            _intervalWriteIdx = (_intervalWriteIdx + 1) % IntervalRingSize;
            if (_intervalCount < IntervalRingSize) _intervalCount++;
            if (ms > _targetVsyncMs * 2.0) _dropCount++;
        }
        DebugLogger.Telemetry.RecordSparklineSample(ms, DebugLogger.Telemetry.LastWinWorkMs);
#endif
    }

    private void RenderLoop()
    {
        var sw = Stopwatch.StartNew();
        double lastTime = sw.Elapsed.TotalSeconds;
        bool firstFrameOfBurst = true;
        WaitHandle[] waitHandles = [_wakeEvent, _cts.Token.WaitHandle];

        while (!_disposed && !_cts.IsCancellationRequested)
        {
          try
          {
            if (ExternalDriveMode)
            {
                WaitHandle.WaitAny(waitHandles);
                continue;
            }

            if (!_isAnimating)
            {
                WaitHandle.WaitAny(waitHandles);
                if (_disposed || _cts.IsCancellationRequested) break;
                lastTime = sw.Elapsed.TotalSeconds;
                firstFrameOfBurst = true;
            }

            long flushT0 = Stopwatch.GetTimestamp();
            int hr = Win32.DwmFlush();
            DebugLogger.Telemetry.LastDwmFlushMs = Stopwatch.GetElapsedTime(flushT0).TotalMilliseconds;
            if (hr != 0)
            {
                Thread.Sleep(4);
            }

            if (_disposed || _cts.IsCancellationRequested) break;

            double now = sw.Elapsed.TotalSeconds;
            double rawDt = now - lastTime;
            lastTime = now;

            if (!firstFrameOfBurst)
            {
                RecordInterval(rawDt * 1000.0);
            }
            firstFrameOfBurst = false;

            double dt = Math.Clamp(rawDt, 0.0005, 0.05);

            double viewportToRender = AdvanceExternal(dt, out bool settledNow);
            long genAtTick;
            lock (_stateLock)
            {
                genAtTick = _impulseGeneration;
            }

            try
            {
                FrameTick?.Invoke(viewportToRender);
                if (settledNow)
                {
                    bool stillSettled;
                    lock (_stateLock)
                    {
                        stillSettled = !_isAnimating && _impulseGeneration == genAtTick;
                    }
                    if (stillSettled)
                    {
                        AnimationSettled?.Invoke(viewportToRender);
                    }
                }
            }
            catch (Exception ex)
            {
                DebugLogger.Log("EngineLoop", $"Frame error: {ex.Message}");
            }
          }
          catch (ObjectDisposedException)
          {
              break;
          }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeSignaled, 1) != 0) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { }
        try { _wakeEvent.Set(); } catch { }

        // Never dispose sync primitives while the render thread could still be using them.
        bool exited = _renderThread == null;
        if (_renderThread != null)
        {
            try { exited = _renderThread.Join(2000); } catch { }
        }
        if (exited)
        {
            try { _wakeEvent.Dispose(); } catch { }
            try { _cts.Dispose(); } catch { }
        }
    }

    private int _disposeSignaled;
}
