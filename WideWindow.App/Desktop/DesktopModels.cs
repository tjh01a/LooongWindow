namespace WideWindow.Desktop;

public sealed class SavedIconPoint
{
    public string Key { get; set; } = string.Empty;
    public int X { get; set; }
    public int Y { get; set; }
}

public sealed class SavedVirtualIconPoint
{
    public string Key { get; set; } = string.Empty;
    public double VirtualX { get; set; }
    public int VirtualY { get; set; }
}

public sealed class NativeDesktopSnapshot
{
    public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;
    public int ScreenWidth { get; set; }
    public int ScreenHeight { get; set; }
    public List<SavedIconPoint> Icons { get; set; } = new();
}

public sealed class VirtualDesktopLayout
{
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public int ScreenWidth { get; set; }
    public int ScreenMultiplier { get; set; }
    public List<SavedVirtualIconPoint> Icons { get; set; } = new();
}

public sealed class DesktopHandles
{
    public IntPtr Progman { get; init; }
    public IntPtr DefView { get; init; }
    public IntPtr ListView { get; init; }
    public IntPtr DesktopWorkerW { get; init; }
    public IntPtr PrimaryMonitorHandle { get; init; }
    public uint ExplorerPid { get; init; }
    public int ScreenWidth { get; init; }
    public int ScreenHeight { get; init; }
    public int MonitorLeft { get; init; }
    public int MonitorTop { get; init; }
    public int WorkLeft { get; init; }
    public int WorkTop { get; init; }
    public int WorkWidth { get; init; }
    public int WorkHeight { get; init; }
    public int WorkRight => WorkLeft + WorkWidth;
    public int WorkBottom => WorkTop + WorkHeight;
    public int DefViewLeft { get; init; }
    public int DefViewTop { get; init; }
    public int DefViewWidth { get; init; }
    public int DefViewHeight { get; init; }
    public int VirtualScreenLeft { get; init; }
    public int VirtualScreenTop { get; init; }
    public int VirtualScreenWidth { get; init; }
    public int VirtualScreenHeight { get; init; }
    public bool IsTaskbarAutoHide { get; init; }
    public uint TaskbarEdge { get; init; } = 3; // ABE_BOTTOM
    public int RefreshRateHz { get; init; }
    public uint Dpi { get; init; }
}
