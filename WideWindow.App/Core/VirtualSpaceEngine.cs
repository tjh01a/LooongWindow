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
    private readonly Thread _renderThread;

    private readonly double[] _intervalRing = new double[IntervalRingSize];
    private int _intervalWriteIdx;
    private int _intervalCount;
    private long _dropCount;
    private double _targetVsyncMs = 1000.0 / 60.0;
    private int _detectedRefreshHz = 60;
    private double _emaIntervalMs;

    private int _screenWidth;
    private int _screenMultiplier;
    private BoundaryMode _boundaryMode;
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
                return NormalizeViewport(_unwrappedCurrentX, _screenWidth, _screenMultiplier, _boundaryMode);
            }
        }
    }

    public bool IsAnimating => _isAnimating;

    public VirtualSpaceEngine(int screenWidth, int refreshRateHz, AppSettings settings)
    {
        _screenWidth = Math.Max(320, screenWidth);
        _detectedRefreshHz = Math.Clamp(refreshRateHz, 30, 1000);
        _targetVsyncMs = 1000.0 / _detectedRefreshHz;
        _emaIntervalMs = _targetVsyncMs;
        DebugLogger.Telemetry.TargetVsyncMs = _targetVsyncMs;
        ApplySettings(settings);

        _renderThread = new Thread(RenderLoop)
        {
            Name = "LooongWindow.AnimationLoop",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _renderThread.Start();
    }

    public void ApplySettings(AppSettings settings)
    {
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
                _unwrappedTargetX = Math.Clamp(_unwrappedTargetX, -half, half);
                _unwrappedCurrentX = Math.Clamp(_unwrappedCurrentX, -half, half);
            }
        }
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
                _emaIntervalMs = _targetVsyncMs;
                DebugLogger.Telemetry.TargetVsyncMs = _targetVsyncMs;
            }
        }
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
            _impulseGeneration++;
            _isAnimating = true;
            DebugLogger.Telemetry.TargetX = NormalizeViewport(_unwrappedTargetX, _screenWidth, _screenMultiplier, _boundaryMode);
            DebugLogger.Telemetry.IsAnimating = true;
        }

        _wakeEvent.Set();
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

        _wakeEvent.Set();
    }

    public void SnapToOrigin()
    {
        lock (_stateLock)
        {
            _unwrappedCurrentX = 0;
            _unwrappedTargetX = 0;
            _velocityX = 0;
            _isGliding = false;
            _impulseGeneration++;
            _isAnimating = false;
            DebugLogger.Telemetry.TargetX = 0;
            DebugLogger.Telemetry.ViewportX = 0;
            DebugLogger.Telemetry.IsAnimating = false;
        }
    }

    public void StopImmediately()
    {
        lock (_stateLock)
        {
            _unwrappedTargetX = _unwrappedCurrentX;
            _velocityX = 0;
            _isGliding = false;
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
            _intervalWriteIdx = 0;
            _intervalCount = 0;
            _dropCount = 0;
        }
        DebugLogger.Telemetry.ResetPerfCounters();
    }

    private void RecordInterval(double ms)
    {
        lock (_stateLock)
        {
            _intervalRing[_intervalWriteIdx] = ms;
            _intervalWriteIdx = (_intervalWriteIdx + 1) % IntervalRingSize;
            if (_intervalCount < IntervalRingSize) _intervalCount++;
            // Smoothly track actual DWM cadence (handles VRR / laptop 60<->165Hz switches / 60..500Hz monitors)
            _emaIntervalMs = _emaIntervalMs <= 0.1 ? ms : (_emaIntervalMs * 0.96 + ms * 0.04);
            if (ms > _targetVsyncMs * 2.0) _dropCount++;
        }
        DebugLogger.Telemetry.RecordSparklineSample(ms, DebugLogger.Telemetry.LastWinWorkMs);
    }

    private void RenderLoop()
    {
        var sw = Stopwatch.StartNew();
        double lastTime = sw.Elapsed.TotalSeconds;
        bool firstFrameOfBurst = true;

        while (!_cts.IsCancellationRequested)
        {
            if (!_isAnimating)
            {
                WaitHandle.WaitAny([_wakeEvent, _cts.Token.WaitHandle]);
                if (_cts.IsCancellationRequested) break;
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

            if (_cts.IsCancellationRequested) break;

            double now = sw.Elapsed.TotalSeconds;
            double rawDt = now - lastTime;
            lastTime = now;

            if (!firstFrameOfBurst)
            {
                RecordInterval(rawDt * 1000.0);
            }
            firstFrameOfBurst = false;

            double dt = Math.Clamp(rawDt, 0.0005, 0.05);

            double viewportToRender;
            bool settledNow = false;
            long genAtTick;

            lock (_stateLock)
            {
                if (_isGliding)
                {
                    _glideElapsedSec += dt;
                    double p = Math.Clamp(_glideElapsedSec / _glideDurationSec, 0.0, 1.0);
                    // Ease-Out Cubic: snappy launch, silky settle, zero overshoot
                    double eased = 1.0 - Math.Pow(1.0 - p, 3.0);
                    _unwrappedCurrentX = _glideStartX + (_glideTargetX - _glideStartX) * eased;
                    if (p >= 1.0)
                    {
                        _isGliding = false;
                        _unwrappedCurrentX = _glideTargetX;
                        _unwrappedTargetX = _glideTargetX;
                        _velocityX = 0;
                        if (_boundaryMode == BoundaryMode.WrapAround)
                        {
                            double total = _screenWidth * (double)_screenMultiplier;
                            _unwrappedCurrentX = WrapSigned(_unwrappedCurrentX, total);
                            _unwrappedTargetX = _unwrappedCurrentX;
                        }
                        _isAnimating = false;
                        DebugLogger.Telemetry.IsAnimating = false;
                        settledNow = true;
                    }
                }
                else
                {
                    // Semi-implicit Euler 2nd-order damped spring-damper with adaptive sub-stepping
                    // Guarantees exact identical curve across 60Hz..360Hz+ and zero overshoot for ζ >= 1.0!
                    double omega = _stiffness;
                    double zeta = _dampingRatio;
                    int subSteps = Math.Clamp((int)Math.Ceiling(dt / 0.0025), 2, 24);
                    double subDt = dt / subSteps;

                    for (int s = 0; s < subSteps; s++)
                    {
                        double displacement = _unwrappedCurrentX - _unwrappedTargetX;
                        double accel = -omega * omega * displacement - 2.0 * zeta * omega * _velocityX;
                        _velocityX += accel * subDt;
                        _unwrappedCurrentX += _velocityX * subDt;
                    }

                    // In bounded mode, gently absorb energy at edges without snapping rigidly
                    if (_boundaryMode == BoundaryMode.Bounded)
                    {
                        double half = GetBoundedHalfSpan(_screenWidth, _screenMultiplier);
                        if (_unwrappedCurrentX < -half - 120) { _unwrappedCurrentX = -half - 120; _velocityX *= 0.25; }
                        else if (_unwrappedCurrentX > half + 120) { _unwrappedCurrentX = half + 120; _velocityX *= 0.25; }
                    }

                    double diff = _unwrappedTargetX - _unwrappedCurrentX;
                    if (Math.Abs(diff) < 0.25 && Math.Abs(_velocityX) < 4.0)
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
                        settledNow = true;
                    }
                }

                genAtTick = _impulseGeneration;
                viewportToRender = NormalizeViewport(_unwrappedCurrentX, _screenWidth, _screenMultiplier, _boundaryMode);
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
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _wakeEvent.Set();
        _renderThread.Join(500);
        _wakeEvent.Dispose();
        _cts.Dispose();
    }
}
