using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using WideWindow.Core;

namespace WideWindow.Diagnostics;

/// <summary>
/// Stage-0 diagnostic trace: CSV recorder enabled ONLY when spring_trace.flag exists in AppSettings.DataDirectory.
/// All file I/O and marker polling happen asynchronously on a dedicated background writer thread with a bounded
/// queue so 320Hz FrameConductor and WindowMoveWorker threads never block or crash on disk exceptions.
/// </summary>
public static class SpringTrace
{
    private const int MaxQueueSize = 16384;

    private static readonly object LifecycleLock = new();
    private static readonly ConcurrentQueue<string> Queue = new();
    private static readonly AutoResetEvent Wake = new(false);
    private static readonly long StartTs = Stopwatch.GetTimestamp();

    private static volatile bool _enabled;
    private static volatile bool _stopping;
    private static int _queueCount;
    private static Thread? _writerThread;
    private static string _csvPath = string.Empty;
    private static string _markPath = string.Empty;

    public static bool Enabled => _enabled;

    public static void InitIfRequested()
    {
        lock (LifecycleLock)
        {
            if (_enabled) return;
            try
            {
                string dir = AppSettings.DataDirectory;
                string flag = Path.Combine(dir, "spring_trace.flag");
                _markPath = Path.Combine(dir, "spring_trace_mark.txt");
                if (!File.Exists(flag)) return;

                Directory.CreateDirectory(dir);
                _csvPath = Path.Combine(dir, "spring_trace.csv");
                _stopping = false;
                _enabled = true;
                _writerThread = new Thread(WriterLoop)
                {
                    Name = "LooongWindow.SpringTraceWriter",
                    IsBackground = true
                };
                _writerThread.Start();
                Mark("trace-start");
            }
            catch
            {
                _enabled = false;
            }
        }
    }

    private static double NowMs => Stopwatch.GetElapsedTime(StartTs).TotalMilliseconds;

    private static string F(double v, string fmt = "F3") => v.ToString(fmt, CultureInfo.InvariantCulture);

    private static void EnqueueLine(string line)
    {
        if (!_enabled) return;
        Queue.Enqueue(line);
        int count = Interlocked.Increment(ref _queueCount);
        if (count > MaxQueueSize && Queue.TryDequeue(out _))
        {
            Interlocked.Decrement(ref _queueCount);
        }
        if (count == 1 || (count & 31) == 0)
        {
            try { Wake.Set(); } catch (ObjectDisposedException) { }
        }
    }

    public static void Frame(double dtMs, double vp, int vpInt, double vel, int exp, int applied, int act, bool anim)
    {
        if (!_enabled) return;
        EnqueueLine($"F,{F(NowMs)},{F(dtMs)},{F(vp)},{vpInt},{F(vel, "F2")},{exp},{applied},{act},{(anim ? 1 : 0)},0,0,0");
    }

    public static void Batch(double vp, double ms, int moved)
    {
        if (!_enabled) return;
        EnqueueLine($"B,{F(NowMs)},0,0,0,0,0,0,0,0,{F(vp)},{F(ms)},{moved}");
    }

    public static void Mark(string text)
    {
        if (!_enabled) return;
        string clean = text.Replace(',', ' ').Replace("\r", " ").Replace("\n", " ");
        EnqueueLine($"M,{F(NowMs)},0,0,0,0,0,0,0,0,0,0,{clean}");
    }

    private static void WriterLoop()
    {
        StreamWriter? writer = null;
        string lastExternalMark = string.Empty;
        long lastMarkCheckMs = 0;
        long written = 0;
        try
        {
            writer = new StreamWriter(_csvPath, false, Encoding.UTF8) { AutoFlush = false };
            writer.WriteLine("kind,tms,dtms,vp,vpint,vel,exp,applied,act,anim,bv,bms,bn");

            while (true)
            {
                if (Queue.IsEmpty)
                {
                    if (_stopping) break;
                    Wake.WaitOne(120);
                }

                while (Queue.TryDequeue(out var line))
                {
                    Interlocked.Decrement(ref _queueCount);
                    writer.WriteLine(line);
                    if (++written % 100 == 0) writer.Flush();
                }

                long nowMs = (long)NowMs;
                if (!_stopping && nowMs - lastMarkCheckMs >= 120 && !string.IsNullOrEmpty(_markPath))
                {
                    lastMarkCheckMs = nowMs;
                    try
                    {
                        if (File.Exists(_markPath))
                        {
                            string content = File.ReadAllText(_markPath).Trim();
                            bool deleted = false;
                            try { File.Delete(_markPath); deleted = true; } catch { }
                            if (content.Length > 0 && (deleted || !string.Equals(content, lastExternalMark, StringComparison.Ordinal)))
                            {
                                lastExternalMark = content;
                                string clean = content.Replace(',', ' ').Replace("\r", " ").Replace("\n", " ");
                                writer.WriteLine($"M,{F(NowMs)},0,0,0,0,0,0,0,0,0,0,ext:{clean}");
                                writer.Flush();
                            }
                        }
                    }
                    catch { }
                }
            }

            writer.Flush();
        }
        catch
        {
            _enabled = false;
        }
        finally
        {
            try { writer?.Dispose(); } catch { }
        }
    }

    public static void Close()
    {
        Thread? t;
        lock (LifecycleLock)
        {
            if (!_enabled && _writerThread == null) return;
            _enabled = false;
            _stopping = true;
            t = _writerThread;
            _writerThread = null;
        }
        try { Wake.Set(); } catch { }
        try { t?.Join(1500); } catch { }
    }
}
