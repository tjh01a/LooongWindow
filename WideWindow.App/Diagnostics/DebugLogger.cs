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
    public long StutterCount { get; set; }
    public bool AutoLogStutters { get; set; } = true;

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
    private long _lastStutterLogTick;

    public void RecordSparklineSample(double intervalMs, double winWorkMs)
    {
        lock (_sparkLock)
        {
            _frameIntervals[_sparkWriteIdx] = (float)intervalMs;
            _winWorkHistory[_sparkWriteIdx] = (float)winWorkMs;
            _sparkWriteIdx = (_sparkWriteIdx + 1) % SparklineSamples;
        }

        if (winWorkMs > PeakWinWorkMs) PeakWinWorkMs = winWorkMs;

        // Only count real dropped frames on the DwmFlush render thread!
        // WindowMoveWorker runs asynchronously off-thread, so its SetWindowPos time doesn't drop icon frames.
        bool isStutter = intervalMs > Math.Max(6.0, TargetVsyncMs * 2.0);
        if (isStutter)
        {
            StutterCount++;
            long now = Environment.TickCount64;
            // Throttle log emission to max 4/sec so stutter logging never floods UI BeginInvoke or WH_MOUSE_LL!
            if (AutoLogStutters && now - Volatile.Read(ref _lastStutterLogTick) >= 250)
            {
                Volatile.Write(ref _lastStutterLogTick, now);
                DebugLogger.Log("Perf",
                    $"STUTTER dt={intervalMs:F2}ms (target={TargetVsyncMs:F2}ms) | icon={LastIconWorkMs:F2}ms win={winWorkMs:F2}ms (moved={LastWinMovedCount} offskip={LastWinSkippedOffscreen}) slowest={LastWinSlowestName}({LastWinSlowestMs:F2}ms)");
            }
        }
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
    private const int MaxRecordingLines = 5000;
    private static readonly ConcurrentQueue<string> UiLines = new();
    private static readonly ConcurrentQueue<string> PendingDebugUiLines = new();
    private static readonly ConcurrentQueue<string> RecordingLines = new();
    private static readonly ConcurrentQueue<string> DiskQueue = new();
    private static readonly AutoResetEvent DiskWake = new(false);
    private static readonly string LogPath = Path.Combine(AppSettings.DataDirectory, "debug.log");
    private static Thread? _writerThread;
    private static volatile bool _shuttingDown;
    private static volatile bool _isRecording;
    private static DateTime _recordingStartTime;

    public static DebugTelemetry Telemetry { get; } = new();
    public static bool IsRecording => _isRecording;
    public static DateTime RecordingStartTime => _recordingStartTime;
    public static int RecordedLineCount => RecordingLines.Count;

    public static void StartRecording()
    {
        while (RecordingLines.TryDequeue(out _)) { }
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
        return (sb.ToString(), _recordingStartTime, endTime, count);
    }

    public static void InitSession()
    {
        try
        {
            Directory.CreateDirectory(AppSettings.DataDirectory);
            File.WriteAllText(LogPath, $"=== LooongWindow Debug Session Started {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} ==={Environment.NewLine}");
        }
        catch
        {
            // Ignore IO errors
        }

        _shuttingDown = false;
        if (_writerThread == null)
        {
            _writerThread = new Thread(DiskWriterLoop)
            {
                Name = "LooongWindow.LogWriter",
                IsBackground = true
            };
            _writerThread.Start();
        }
    }

    public static void Log(string category, string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss.fff}] [{category}] {message}";
        UiLines.Enqueue(line);
        while (UiLines.Count > MaxLines && UiLines.TryDequeue(out _)) { }

        PendingDebugUiLines.Enqueue(line);
        while (PendingDebugUiLines.Count > 200 && PendingDebugUiLines.TryDequeue(out _)) { }

        if (_isRecording)
        {
            RecordingLines.Enqueue(line);
            while (RecordingLines.Count > MaxRecordingLines && RecordingLines.TryDequeue(out _)) { }
        }

        DiskQueue.Enqueue(line);
        DiskWake.Set();
    }

    public static string DrainPendingDebugUiLines()
    {
        if (PendingDebugUiLines.IsEmpty) return string.Empty;
        var sb = new StringBuilder();
        while (PendingDebugUiLines.TryDequeue(out var line))
        {
            sb.AppendLine(line);
        }
        return sb.ToString();
    }

    private static void DiskWriterLoop()
    {
        var batch = new StringBuilder(4096);
        while (true)
        {
            if (DiskQueue.IsEmpty)
            {
                if (_shuttingDown) break;
                DiskWake.WaitOne(250);
            }

            batch.Clear();
            while (DiskQueue.TryDequeue(out var line))
            {
                batch.AppendLine(line);
            }

            if (batch.Length > 0)
            {
                try
                {
                    File.AppendAllText(LogPath, batch.ToString());
                }
                catch
                {
                    // Ignore transient IO lock
                }
            }
        }
    }

    public static void FlushAndStop()
    {
        _shuttingDown = true;
        DiskWake.Set();
        _writerThread?.Join(400);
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
    }

    public static string LogFilePath => LogPath;
}
