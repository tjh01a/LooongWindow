using System.Collections.Concurrent;
using System.Text;
using WideWindow.Core;

namespace WideWindow.Diagnostics;

public sealed class DebugTelemetry
{
    public const int SparklineSamples = 120;

    public string ActiveEngine { get; set; } = "GpuDirectComposition";
    public string Phase { get; set; } = "Native";
    public string GpuVendor { get; set; } = "-";
    public string GpuAdapterName { get; set; } = "-";
    public string GpuFeatureLevel { get; set; } = "-";
    public double TargetVsyncMs { get; set; } = 3.125;

    public double ViewportX { get; set; }
    public double TargetX { get; set; }
    public bool IsAnimating { get; set; }
    public double LastFrameMs { get; set; }
    public double AvgFrameMs { get; set; }
    public double LastGpuDrawMs { get; set; }
    public double LastDwmFlushMs { get; set; }
    public double LastIconWorkMs { get; set; }
    public double LastWinWorkMs { get; set; }
    public double PeakWinWorkMs { get; set; }
    public int LastWinMovedCount { get; set; }
    public int LastWinSkippedOffscreen { get; set; }
    public int LastWinSkippedUnchanged { get; set; }
    public string LastWinSlowestName { get; set; } = "-";
    public double LastWinSlowestMs { get; set; }
    private long _stutterCount;
    private volatile bool _autoLogStutters = true;
    public long StutterCount
    {
        get => Interlocked.Read(ref _stutterCount);
        set => Interlocked.Exchange(ref _stutterCount, value);
    }
    public bool AutoLogStutters
    {
        get => _autoLogStutters;
        set => _autoLogStutters = value;
    }

    public int LastDrawQuads { get; set; }
    public int CachedSprites { get; set; }
    public string OverlayZOrder { get; set; } = "-";
    public int LastDirtyIcons { get; set; }
    public long TotalFrames { get; set; }
    public double IntervalP50Ms { get; set; }
    public double IntervalP95Ms { get; set; }
    public double IntervalP99Ms { get; set; }
    public double IntervalMaxMs { get; set; }
    public long IntervalDrops { get; set; }
    public long HandoffCount { get; set; }
    public double LastHandoffMs { get; set; }
    public long WheelEventsSeen { get; set; }
    public long WheelEventsIntercepted { get; set; }
    public string LastWheelDecision { get; set; } = "(尚未检测到滚轮)";
    public string LastSleepStatus { get; set; } = "Active";

    private readonly object _sparkLock = new();
    private readonly float[] _frameIntervals = new float[SparklineSamples];
    private readonly float[] _winWorkHistory = new float[SparklineSamples];
    private int _sparkWriteIdx;
#if DEBUG
    private long _lastStutterLogTick;
#endif

    public void RecordSparklineSample(double intervalMs, double winWorkMs)
    {
#if !DEBUG
        return;
#else
        lock (_sparkLock)
        {
            _frameIntervals[_sparkWriteIdx] = (float)intervalMs;
            _winWorkHistory[_sparkWriteIdx] = (float)winWorkMs;
            _sparkWriteIdx = (_sparkWriteIdx + 1) % SparklineSamples;
        }

        if (winWorkMs > PeakWinWorkMs) PeakWinWorkMs = winWorkMs;

        // Only count real dropped frames on the DwmFlush render thread!
        // WindowMoveWorker runs asynchronously off-thread, so its SetWindowPos time doesn't drop icon frames.
        bool isStutter = intervalMs > Math.Max(5.0, TargetVsyncMs * 1.8);
        if (isStutter)
        {
            Interlocked.Increment(ref _stutterCount);
            long now = Environment.TickCount64;
            // Throttle log emission to max 4/sec so stutter logging never floods UI BeginInvoke or WH_MOUSE_LL!
            if (_autoLogStutters && now - Volatile.Read(ref _lastStutterLogTick) >= 250)
            {
                Volatile.Write(ref _lastStutterLogTick, now);
                DebugLogger.Log("Perf",
                    $"STUTTER dt={intervalMs:F2}ms (target={TargetVsyncMs:F2}ms) | icon={LastIconWorkMs:F2}ms win={winWorkMs:F2}ms (moved={LastWinMovedCount} offskip={LastWinSkippedOffscreen}) slowest={LastWinSlowestName}({LastWinSlowestMs:F2}ms)");
            }
        }
#endif
    }

    public void CopySparkline(float[] intervalsOut, float[] winWorkOut)
    {
        lock (_sparkLock)
        {
            int n = Math.Min(SparklineSamples, Math.Min(intervalsOut.Length, winWorkOut.Length));
            for (int i = 0; i < n; i++)
            {
                int idx = (_sparkWriteIdx + i) % SparklineSamples;
                intervalsOut[i] = _frameIntervals[idx];
                winWorkOut[i] = _winWorkHistory[idx];
            }
        }
    }

    public string BuildIntervalHistogramMarkdown()
    {
        int bLe4 = 0, b4to6 = 0, b6to10 = 0, b10to16 = 0, bGt16 = 0, valid = 0;
        float maxI = 0, maxW = 0;
        lock (_sparkLock)
        {
            for (int i = 0; i < SparklineSamples; i++)
            {
                float ms = _frameIntervals[i];
                if (ms <= 0.01f) continue;
                valid++;
                if (ms > maxI) maxI = ms;
                if (_winWorkHistory[i] > maxW) maxW = _winWorkHistory[i];
                if (ms <= 4f) bLe4++;
                else if (ms <= 6f) b4to6++;
                else if (ms <= 10f) b6to10++;
                else if (ms <= 16.6f) b10to16++;
                else bGt16++;
            }
        }

        if (valid == 0) return "- 尚无有效滚动帧样本。";
        var sb = new StringBuilder();
        sb.AppendLine($"- 最近有效样本数: `{valid}` | 区间最大间隔: `{maxI:F2}ms` | 区间最大窗口耗时: `{maxW:F2}ms`");
        sb.AppendLine($"- `<= 4ms`: {bLe4} ({bLe4 * 100.0 / valid:F1}%)");
        sb.AppendLine($"- `4 ~ 6ms`: {b4to6} ({b4to6 * 100.0 / valid:F1}%)");
        sb.AppendLine($"- `6 ~ 10ms`: {b6to10} ({b6to10 * 100.0 / valid:F1}%)");
        sb.AppendLine($"- `10 ~ 16.6ms`: {b10to16} ({b10to16 * 100.0 / valid:F1}%)");
        sb.AppendLine($"- `> 16.6ms`: {bGt16} ({bGt16 * 100.0 / valid:F1}%)");
        return sb.ToString().TrimEnd();
    }

    public void ResetPerfCounters()
    {
        lock (_sparkLock)
        {
            Array.Clear(_frameIntervals);
            Array.Clear(_winWorkHistory);
            _sparkWriteIdx = 0;
        }
        PeakWinWorkMs = 0;
        StutterCount = 0;
        IntervalDrops = 0;
        IntervalMaxMs = 0;
        LastWinSlowestMs = 0;
        LastWinSlowestName = "-";
    }
}

/// <summary>
/// Lock-free / async-writer logger so WH_MOUSE_LL and the 320Hz render loop never block on disk I/O.
/// </summary>
public static class DebugLogger
{
    private const int MaxLines = 1000;
    private const int MaxPendingUiLines = 200;
    private const int MaxRecordingLines = 5000;
    private const int MaxDiskQueueLines = 10000;
    private static readonly ConcurrentQueue<string> UiLines = new();
    private static readonly ConcurrentQueue<string> PendingDebugUiLines = new();
    private static readonly ConcurrentQueue<string> RecordingLines = new();
    private static readonly ConcurrentQueue<string> DiskQueue = new();
    private static int _uiLineCount;
    private static int _pendingUiLineCount;
    private static int _recordingLineCount;
    private static int _diskQueueCount;
    private static readonly AutoResetEvent DiskWake = new(false);
    private static readonly object WriterInitLock = new();
    private static readonly string LogPath = Path.Combine(AppSettings.DataDirectory, "debug.log");
    private static readonly string PrevLogPath = Path.Combine(AppSettings.DataDirectory, "debug.previous.log");
    private static readonly string[] RecentRing = new string[64];
    private static int _recentWriteIdx;
    private static readonly object RecentLock = new();
    private static Thread? _writerThread;
    private static volatile bool _shuttingDown;
    private static volatile bool _isRecording;
    private static DateTime _recordingStartTime;

    public static DebugTelemetry Telemetry { get; } = new();
    public static bool IsRecording => _isRecording;
    public static DateTime RecordingStartTime => _recordingStartTime;
    public static int RecordedLineCount => Math.Max(0, Volatile.Read(ref _recordingLineCount));

    public static void StartRecording()
    {
        while (RecordingLines.TryDequeue(out _)) { }
        Interlocked.Exchange(ref _recordingLineCount, 0);
        _recordingStartTime = DateTime.Now;
        _isRecording = true;
        Log("Rec", $"=== 开始录制定向调试日志 ({_recordingStartTime:HH:mm:ss.fff}) ===");
    }

    public static (string ClipText, DateTime StartTime, DateTime EndTime, int LineCount) StopRecording()
    {
        DateTime endTime = DateTime.Now;
        if (_isRecording)
        {
            Log("Rec", $"=== 结束录制 ({endTime:HH:mm:ss.fff}, 耗时 {(endTime - _recordingStartTime).TotalSeconds:F1}s) ===");
        }
        _isRecording = false;

        var sb = new StringBuilder();
        int count = 0;
        while (RecordingLines.TryDequeue(out var line))
        {
            sb.AppendLine(line);
            count++;
        }
        Interlocked.Exchange(ref _recordingLineCount, 0);
        return (sb.ToString(), _recordingStartTime, endTime, count);
    }

    public static void InitSession()
    {
#if !DEBUG
        return;
#else
        try
        {
            Directory.CreateDirectory(AppSettings.DataDirectory);
            // Preserve previous session's log (contains pre-crash diagnostics) instead of destroying evidence.
            if (File.Exists(LogPath))
            {
                try { File.Copy(LogPath, PrevLogPath, overwrite: true); } catch { }
            }
            File.WriteAllText(LogPath, $"=== LooongWindow Debug Session Started {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} ==={Environment.NewLine}");
        }
        catch
        {
            // Ignore IO errors
        }

        _shuttingDown = false;
        lock (WriterInitLock)
        {
            if (_writerThread == null || !_writerThread.IsAlive)
            {
                _writerThread = new Thread(DiskWriterLoop)
                {
                    Name = "LooongWindow.LogWriter",
                    IsBackground = true
                };
                _writerThread.Start();
            }
        }
#endif
    }

    [System.Diagnostics.Conditional("DEBUG")]
    public static void Log(string category, string message)
    {
#if DEBUG
        string line = $"[{DateTime.Now:HH:mm:ss.fff}] [{category}] {message}";
        lock (RecentLock)
        {
            RecentRing[_recentWriteIdx] = line;
            _recentWriteIdx = (_recentWriteIdx + 1) % RecentRing.Length;
        }

        UiLines.Enqueue(line);
        if (Interlocked.Increment(ref _uiLineCount) > MaxLines && UiLines.TryDequeue(out _))
            Interlocked.Decrement(ref _uiLineCount);

        PendingDebugUiLines.Enqueue(line);
        if (Interlocked.Increment(ref _pendingUiLineCount) > MaxPendingUiLines && PendingDebugUiLines.TryDequeue(out _))
            Interlocked.Decrement(ref _pendingUiLineCount);

        if (_isRecording)
        {
            RecordingLines.Enqueue(line);
            if (Interlocked.Increment(ref _recordingLineCount) > MaxRecordingLines && RecordingLines.TryDequeue(out _))
                Interlocked.Decrement(ref _recordingLineCount);
        }

        // Bounded disk queue prevents unbounded OOM if disk is full or log file is locked.
        DiskQueue.Enqueue(line);
        int qCount = Interlocked.Increment(ref _diskQueueCount);
        if (qCount > MaxDiskQueueLines && DiskQueue.TryDequeue(out _))
        {
            Interlocked.Decrement(ref _diskQueueCount);
        }
        if (qCount == 1 || (qCount & 15) == 0)
        {
            try { DiskWake.Set(); } catch (ObjectDisposedException) { }
        }
#endif
    }

    public static string DrainPendingDebugUiLines()
    {
        if (PendingDebugUiLines.IsEmpty) return string.Empty;
        var sb = new StringBuilder();
        int drained = 0;
        while (PendingDebugUiLines.TryDequeue(out var line))
        {
            sb.AppendLine(line);
            drained++;
        }
        if (drained > 0) Interlocked.Add(ref _pendingUiLineCount, -drained);
        return sb.ToString();
    }

    public static string[] GetRecentLines(int count)
    {
        count = Math.Clamp(count, 1, RecentRing.Length);
        lock (RecentLock)
        {
            var result = new List<string>(count);
            for (int i = RecentRing.Length - 1; i >= 0 && result.Count < count; i--)
            {
                int idx = (_recentWriteIdx + i) % RecentRing.Length;
                string? l = RecentRing[idx];
                if (l != null) result.Add(l);
            }
            result.Reverse();
            return result.ToArray();
        }
    }

    private static void DiskWriterLoop()
    {
        var batch = new StringBuilder(8192);
        StreamWriter? writer = null;
        try
        {
            while (true)
            {
                if (DiskQueue.IsEmpty)
                {
                    if (_shuttingDown) break;
                    DiskWake.WaitOne(250);
                }

                batch.Clear();
                int drained = 0;
                while (DiskQueue.TryDequeue(out var line))
                {
                    batch.AppendLine(line);
                    drained++;
                    if (drained >= 512) break;
                }
                if (drained > 0) Interlocked.Add(ref _diskQueueCount, -drained);
                if (batch.Length == 0) continue;

                try
                {
                    if (writer == null)
                    {
                        Directory.CreateDirectory(AppSettings.DataDirectory);
                        var fs = new FileStream(LogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                        writer = new StreamWriter(fs, Encoding.UTF8) { AutoFlush = false };
                    }
                    writer.Write(batch.ToString());
                    writer.Flush();
                }
                catch
                {
                    // Recover from transient AV/disk lock without killing the writer thread or leaking memory.
                    try { writer?.Dispose(); } catch { }
                    writer = null;
                    if (_shuttingDown) break;
                    Thread.Sleep(500);
                }
            }
        }
        finally
        {
            try { writer?.Dispose(); } catch { }
            lock (WriterInitLock) _writerThread = null;
        }
    }

    public static void FlushAndStop()
    {
        Thread? t;
        lock (WriterInitLock) t = _writerThread;
        if (_shuttingDown) { t?.Join(2000); return; }
        _shuttingDown = true;
        try { DiskWake.Set(); } catch { }
        t?.Join(2500);
    }

    public static string GetAllLines()
    {
        var sb = new StringBuilder();
        foreach (var line in UiLines)
        {
            sb.AppendLine(line);
        }
        return sb.ToString();
    }

    public static void Clear()
    {
        while (UiLines.TryDequeue(out _)) { }
        while (PendingDebugUiLines.TryDequeue(out _)) { }
        Interlocked.Exchange(ref _uiLineCount, 0);
        Interlocked.Exchange(ref _pendingUiLineCount, 0);
        lock (RecentLock)
        {
            Array.Clear(RecentRing);
            _recentWriteIdx = 0;
        }
    }

    public static string LogFilePath => LogPath;
}
